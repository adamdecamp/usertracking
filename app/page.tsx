'use client';
import {
  lazy,
  useCallback,
  useDeferredValue,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  Suspense
} from 'react';
import {ComplianceTrendChart} from './components/ComplianceTrendChart';
import {recordComplianceHistory} from './application/compliance-trend';
import {InputError} from './input-error';
import {
  applyColorScheme,
  colorSchemeStorageKey,
  defaultColorSchemeId,
  storedColorSchemeChoice,
  resolveColorScheme,
  type ColorSchemeChoice
} from './color-schemes';

import {LiveProcessingStatus} from './components/LiveProcessingStatus';
import {SidewaysScrollHint} from './components/SidewaysScrollHint';
import {useProcessingStatus} from './components/useProcessingStatus';
import {runEvidenceMoveBatches} from './application/evidence-move-batch';
import {
  leaseRenewFailureSuperseded,
  leaseRenewGraceRemainingMs,
  leaseRenewalFailureBlocks
} from './application/lease-renewal';
import {fullAccessLostWarning} from './application/full-access-watch';
import {useRecoveryCenter} from './components/useRecoveryCenter';
import {atCommitCheck, atCommitSuffix, retargetArtifactPath, retargetInSystem} from './application/move-review';
import {queuedAtCommit, reworkHistory} from './application/rework-queue';
import {retargetQueuedRenames} from './application/queued-renames';
import {compressedRecord, missingHashAudit} from './application/record-hashes';
import {reworkNotFiledReason, unusablePathReason} from './application/scan-rejection';
import {AccessModeGate, OperatorIdentityGate, SessionLock} from './components/SessionPanels';
import {LastLogonNotice} from './components/LastLogonNotice';
import {useLastLogonNotice} from './components/useLastLogonNotice';
import {LegacyWorkspaceRecoveryPanel} from './components/LegacyWorkspaceRecoveryPanel';
import {ReadOnlyRecoveryPanel} from './components/ReadOnlyRecoveryPanel';
import {DirectoryHeader} from './components/DirectoryHeader';

import {AccessibleModal} from './components/AccessibleModal';
import {PassphrasePrompt} from './components/PassphrasePrompt';
import {ConfirmationCenter, requestConfirmation} from './components/ConfirmationCenter';
import {PendingPublicationLayer, acquireLeaseOrTakeOver} from './components/PendingPublicationLayer';
import {NotificationCenter, notify, replaceNotice} from './components/NotificationCenter';
import type {SessionChangeSummary} from './components/SessionChangeIndicator';
import {OperatorDashboardHeader, type SyncButtonLabel} from './components/OperatorDashboardHeader';
import {configureRecognitionAliasBridge} from './components/RenamerReview';
import type {RestoreCandidate, RestoreDrillResult} from './components/RecoveryPanel';
import {DirectoryPagination, SyncScopeModal} from './components/TrackerViewParts';
import {SortableHeading} from './components/SortableHeading';
import {OutlookIntakePanel} from './components/OutlookIntakePanel';

import {createAuditAnchorReceipt} from './audit-anchor';
import {publicationPhaseLabel, publicationPollDelay, waitForEvidenceReceipt} from './application/publication-progress';
import {
  CommitJobUnreachableError,
  commitPanelDetail,
  commitPanelPhase,
  completedCommitResponse,
  decodeCommitJobStatus,
  pollCommitJob,
  type BackgroundCommitRequest
} from './application/background-commit';
import {startCommit} from './application/background-commit-start';
import {failLogOffCommit, finishLogOffCommit, logOffCommitRequest} from './application/log-off-commit';
import {
  derivedAffiliatedOrganizations,
  formatAffiliatedOrganizations,
  normalizeAffiliatedOrganizations,
  userMatchesDirectoryQuery,
  withSaarDesignationAffiliation
} from './affiliated-organization-utils';
import {sha256Hex} from './backup-utils';

import {
  classifyEvidenceCollision,
  distinctByPath,
  findLoosePdfZipCollisions,
  retainUnfinishedCleanup,
  selectLoosePdfCleanupCandidates,
  selectSupersededEvidence,
  shouldReopenCleanupReview,
  cleanupCountThatReopens,
  supersedingEvidenceApproval
} from './cleanup-utils';
import {mapWithConcurrency} from './concurrency-utils';
import {csvRows, filteredDirectoryCsvRows} from './csv-utils';
import {
  documentNeedsFilenameNormalization,
  insideArchiveTree,
  normalizeFilenameOrganization,
  organizationFromFolderPath,
  validOrganizationFolderName
} from './document-renamer-utils';
import {documentOnlyUsers, newUserPossibleMatches} from './application/document-only-users';
import {deletedUserScopes, identityOrganizationKey} from './application/user-identity-duplicate';
import {errorAuditAction, errorDetail, oneLineText as oneLine} from './error-utils';
import {changeDescription} from './domain/change-description';
import {
  accountStateLabel,
  accountStatesWithArticles,
  disableUserPatch,
  isInProgressUser,
  mixesEnabledAndDisabled
} from './domain/user-account-status';
import {
  accountStateSaarPassesStorageGate,
  preflightArchivedDisabledSaars,
  preflightArchivedSaarArtifacts,
  syncProvenanceEvidence
} from './application/sync-saar-account';
import {installGlobalErrorReporting} from './error-report-events';
import {
  isDirectoryHandle,
  isFileHandle,
  requiredMapValue,
  shutdownRequestReason,
  storedDirectoryPreferences
} from './page-type-guards';
import {downloadJsonFile} from './file-download';
import {emptyLastLogonRecord} from './last-logon-utils';
import {
  acceptsEvidenceExtension,
  evidenceFileLimit,
  inspectEvidenceBytes,
  validateReadableOrStrictEncryptedEvidence
} from './evidence-validation';
import {
  artifactKindFromFilename,
  type ArtifactKind,
  artifactKinds,
  artifactStorageFolder,
  canRecoverNewUserSaarFromForm,
  canonicalArtifactKind,
  canonicalEvidenceFilename,
  canonicalValidatedSaarFilename,
  disabledSaarFilename,
  evidenceFilenamePassesStorageGate,
  filenameIdentityMatches,
  filenameMatchesKind,
  identityFromFilename,
  identityKey,
  legacy8570MemoFilename,
  looksLikeEvidenceFilename,
  normalizeFilenameDate,
  organizationArtifactStorageFolder,
  organizationFrom,
  parseDate,
  pdfFilenameNeedsRework,
  validateNewUserSaarFilename,
  zipFilenameNeedsRework
} from './filename-utils';

import {newestArtifactFor, newestMatch, requiredKinds, statusFor} from './user-status-utils';
import {indexEvidenceByIdentity, matchingEvidenceForUser} from './evidence-match-utils';

import {
  individualNotificationBody,
  outlookDraftSubject,
  notificationTemplateFor,
  type NotificationIssue,
  type NotificationState,
  type NotificationTemplate
} from './notification-utils';
import {
  organizationStatusPackageRequiresPassphrase,
  organizationStatusTrustNote,
  parseOrganizationStatusPackage
} from './organization-status-package';
import {withOperationTimeout, withReadRetry} from './operation-timeout';
import {defaultDirectoryPageSize, directoryPageSize, paginateItems} from './pagination-utils';
import {
  PortableStorageBusyError,
  SessionLeaseLostError,
  portableFetch,
  startPortablePresenceHeartbeat
} from './portable-request-utils';
import {normalizePrivilegedTypes, privilegedTypeMatches} from './privileged-type-utils';
import {isLegacyImport, shouldReadPdfForFilenameNormalization, syncModeLabel, type SyncMode} from './sync-mode-utils';
import {verifySyncProvenance} from './provenance-utils';
import {saarEmailAdmission} from './saar-ingest-utils';
import {waitingFilesText} from './application/commit-waiting';
import {type SaarReadResult} from './application/saar-reader';
import {saarReadFromFields} from './application/saar-read-result';
import {createSyncDigests, digestOfCheckedBytes, type FileDigest} from './application/sync-file-digests';
import {syncSaarReturns, type SyncSaarReturn} from './application/sync-saar-returns';
import {moveSyncSaarReturns, syncSaarMoveMessage} from './application/sync-saar-move';
import {heldSaarTemplateNames, isHeldSaarTemplateName} from './application/saar-template-names';
import {
  addSaarCandidate,
  changedVersionAuditLines,
  committedNamesakeFrom,
  contentChangedFrom,
  contentRecheckDue,
  preferCommittedNamesake,
  recordedPdfRecheckKeys
} from './application/sync-changed-evidence';
import {
  accessModeCanWrite,
  automaticSaveAllowed,
  idleActivityTime,
  idleClockBusy,
  idleTimeoutMs,
  laterTimestamp,
  sessionIdleExpired,
  type AccessMode
} from './session-utils';
import {
  fileInUseReason,
  isFileInUseError,
  isSyncCancellation,
  syncIndexEntryMatches,
  syncIndexKey,
  throwIfSyncCancelled,
  unpackPortableScan,
  type SyncIndexEntry
} from './sync-utils';
import {officialEmailUpdate} from './user-update-utils';
import {requirementAppliesToUser} from './user-requirements';
import {applicationVersion, complianceRuleSetVersion, evidenceValidationCacheVersion} from './version';
import {
  applySyncArtifactProvenance,
  automaticDatabaseCompressionCandidateIds,
  clearComplianceNotificationHistory,
  duplicateContentGroups,
  evidenceAssociationMatchesTransfer,
  isComplianceNotificationChange,
  newestSaarAccountState,
  proposedNewUserArtifacts,
  reactivationSaarEligibility,
  reconcileEvidence,
  reconciliationIncludesEvidence,
  recordBatchIssueNotificationHistory,
  recordComplianceNotificationHistory,
  recordIndividualComplianceNotificationHistory,
  recordOrganizationNoticeHistory,
  removePreflightArchivedArtifacts,
  requiresSaarFormClassification,
  saarAccountMetadata,
  saarAccountMetadataUpdate,
  shouldDisableUserFromSaarState,
  type ReconciliationIssue
} from './workflow-utils';
import type {Artifact, ChangeRecord, RecognitionAlias, SystemRecord, UserRecord} from './domain/tracker-models';
import {saarRequestLimit, withinSaarRequestLimit, type SaarRequest} from './domain/saar-requests';
import {decodeTrackerManifest, stripDemoData} from './application/manifest-service';

import {calendarDateIn, complianceTimeZoneFor, isValidTimeZone, registerSystemTimeZones} from './compliance-time-zone';
import {approvedNewUserRecord} from './sync-review-utils';
import {SystemTimeZoneGate} from './components/TimeZonePrompt';
import {OrganizationContactsModal} from './components/OrganizationsModal';
import {OrganizationStatusModal} from './components/OrganizationStatusModal';
import {describeSystemEdit, systemEditIsUnchanged} from './application/system-edit';
import {dashboardStats, issueItemsLabel} from './application/dashboard-stats';
import {inProgressSaarWaitingOn} from './application/in-progress-users';
import {StorageHealthCard} from './components/StorageHealthCard';
import {waitForIdle} from './idle-wait';
import {DirectoryRow} from './components/DirectoryRow';
import {ShareWithOrganizationsModal} from './components/ShareWithOrganizationsModal';
import type {ContactView} from './components/MessageAutomation';
import {
  complianceFilterAll,
  complianceFilterOnlyUnderException,
  complianceLabels,
  matchesComplianceFilter
} from './application/user-compliance';
import {
  type AccountFilter,
  type ArtifactFilter,
  activeOnlyAccountFilter,
  defaultAccountFilter,
  type EmailFilter,
  matchesAccountFilter,
  matchesDocumentStatusFilter,
  matchesSaarFilter,
  restoredFixedDirectoryFilters,
  type RoleFilter,
  type SaarFilter,
  type StatusFilter
} from './application/directory-filters';
import {
  defaultDirectorySort,
  nextDirectorySort,
  sortDirectoryUsers,
  type DirectorySort
} from './application/directory-sort';
import {
  SaveGenerations,
  staleSyncReviewMessage,
  staleSyncReviewTitle,
  syncReviewIsCurrent
} from './application/sync-review-guard';
import {commitWarningsAuditSuffix, SystemCommitPayloadCache} from './application/system-commit-service';
import {startupCheckTimer, verificationSessionNotice} from './application/storage-verification';
import {
  requestRestore,
  RestoreCancelledError,
  restoreAudit,
  restoredAnyway,
  restoreFailure
} from './application/guided-restore';
import {validateOperatorFullName} from './operator-identity';
import type {
  ArchiveCandidate,
  AuditView,
  BrowserFileRef,
  BrowserScanCacheState,
  CachedMapping,
  CollisionCandidate,
  CollisionResolution,
  CollisionStage,
  DirectoryWithEntries,
  DisabledStatusUpdate,
  EvidenceHandle,
  IdentityConflict,
  PendingSync,
  PortableFileRef,
  PortableRoot,
  ReactivationCandidate,
  ReworkCandidate,
  ScanRejection,
  ScannedEvidence,
  StorageHealth,
  StorageRoot,
  SyncCandidate,
  SyncNewUser
} from './tracker-workflow-types';

import {formatDeleteUserCompletionAudit} from './application/user-deletion-service';
import {
  applySaarUserPatch,
  deletedUserMove,
  inProgressDeleteRefusal,
  inProgressIdentityLocked,
  withSaarUserPatch,
  type SaarUserPatch
} from './application/saar-in-progress-lifecycle';
import {
  changedLocalCopyNotice,
  droppedMappingsNotice,
  organizationListRecovery,
  readOnlyRecoveryFor,
  type ReadOnlyRecovery
} from './application/read-only-recovery';
import {isOfflineSnapshotSystem, offlineSnapshotRecords} from './application/offline-snapshot';
import {userInformationEditNotice} from './application/user-information-edit';
import {possibleDuplicateUserIssues, userInformationEditConflicts} from './application/user-match-service';

import {renamerProposalState} from './application/renamer-review-service';

import {
  applyConfirmedUserMatches,
  editedUserEvidenceReconciliation,
  retryableSyncCandidates,
  successfulMatchedProfileCount,
  dropMatchesBehindUnreworked,
  leaveMatchesUnrecorded
} from './application/sync-user-match-application';

import {
  filenameExtractionProvenance,
  mergeExtractionProvenance,
  operatorProvenance,
  saarExtractionProvenance
} from './application/extraction-provenance';
import {
  advanceSyncJob,
  createSyncJob,
  syncStageForProgress,
  type SyncJobCheckpoint
} from './application/sync-job-state';
import {
  clearLastResult,
  lastResultsNotice,
  readLastResults,
  recordsFingerprint,
  restoredSyncReview,
  saveLastResult,
  savedReconciliation,
  savedSyncReview,
  type LastResultKind
} from './application/last-results';
import {createKeyedSerialQueue} from './application/keyed-serial-queue';
import {
  followOrganizedFile,
  heldMovesNote,
  organizingEvidenceDetail,
  queuedMoveGoneMessage,
  queuedMovesKeptWarning,
  queuedMovesStand,
  queuedMovesStopNote,
  recordedQueuedPaths,
  reviewNotSavedMessage,
  syncBusyMessage,
  syncEndedEarly,
  syncReviewNotCleared,
  syncRunMoves,
  withoutStaleSyncReview
} from './application/sync-run-moves';
import {LastResultsPanel, type LastResultsState} from './components/LastResultsPanel';

import {individualEmailCc} from './domain/organization-contacts';
import {noticePolicyFor} from './domain/organization-notice-policy';
import {
  newOrganizationNoticeId,
  prepareOrganizationNotice,
  type OrganizationNoticeEntry
} from './application/organization-notice';
import {withoutReworkMarker} from './rework-marker';
import {createEvidenceRechecker} from './application/evidence-recheck';
import {isRecordedEvidence, recordedEvidenceKeys, signatureCheckDue} from './evidence-signature';
import {keepScanAfterRenames, renamedEvidenceNeedsRescan} from './application/renamed-evidence';

import {
  newPendingEvidenceMove,
  updatePendingEvidenceQueue,
  withPendingMoves,
  type PendingEvidenceMove
} from './domain/pending-evidence-moves';
import {
  drainQueuedEvidenceMoves,
  queuedMoveOperations,
  publishWarnings,
  queuedMovesPhase,
  withMoveWarnings,
  type PreparedPublishResponse
} from './application/commit-preparation';

import {decodeJsonResponse} from './infrastructure/runtime-decoders';
import {
  decodeAuditViewResponse,
  decodeOperatorProfileResponse,
  decodeRestoreCandidates,
  decodeRestoreDrillResponse,
  decodeStateCommitResponse,
  decodeSyncPipelineResponse,
  launcherSerializerByteLimit
} from './infrastructure/launcher-response-decoders';

import {
  downgradeLauncherSession,
  launcherHeaders,
  launcherPost,
  openLauncherSession,
  startLauncherProtectedOperation,
  upgradeLauncherSession
} from './infrastructure/launcher-session-client';
import {
  isLegacyWorkspaceRecoveryRequired,
  readLegacyWorkspaceRecovery
} from './infrastructure/legacy-workspace-recovery';
import {
  decodeCachedMappingResponse,
  decodeOperationReceipt,
  decodeOperatorDirectoryResponse,
  decodePublishResponse,
  decodeSelectedFolderResponse,
  decodeWorkspacePublicationProgress,
  decodeWorkspaceStatusResponse,
  type LastLogonRecord,
  type LegacyWorkspaceRecoveryResult,
  type LegacyWorkspaceRecoveryStatus,
  type OperatorDirectoryEntry,
  type PublishResponse,
  type StorageVerificationResponse as StorageVerificationResult
} from './infrastructure/portable-contracts';
import {
  acquireLease,
  activePortableStorageRequests,
  appendAudit,
  appendAudits,
  backgroundSaveDebounceMs,
  browserOperationalDirectory,
  browserSupportDirectory,
  currentActor,
  isPortableRoot,
  lastFullAccessWatch,
  leaseConfirmedAtMs,
  leaseHolderMessage,
  leaseRenewMs,
  manifestChecksumFilename,
  manifestFilename,
  portableNetworkWriteTimeoutMs,
  portableRequest,
  renewOrReacquireLease,
  reportOperationalError,
  requireActiveLease,
  rootFor,
  shutdownPublicationTimeoutMs,
  systemRoots,
  trackerWindow,
  verifyBrowserAudit,
  waitForPortableStorageIdle
} from './storage-session';
import {
  commitSyncRuns,
  flushPendingErrorReports,
  listRestoreCandidates,
  organizationArtifactDirectory,
  organizationIncomingDirectory,
  persistSyncJob,
  portableFile,
  readBrowserSyncIndex,
  readLastLogon,
  readManifest,
  readManifestAfterStorageSettles,
  readManifestReadOnly,
  readSyncJob,
  readVerifiedBackup,
  releaseLease,
  renamerCandidateLimit,
  renamerReadConcurrency,
  saarReadConcurrency,
  safeFilePart,
  scanPathKey,
  shutdownLeaseReleaseTimeoutMs,
  trackedBackupWrite,
  verifyMappedStorageHealth,
  warnAuditFailure,
  withStorageMutationTimeout,
  writeBrowserSyncIndex,
  writeTextFile,
  writeVersionedBackup
} from './system-storage';
import {
  type ReworkRetentionResult,
  applyEvidenceRename,
  archiveArtifactsBatch,
  archiveEvidenceBatch,
  compressEvidenceBatch,
  reworkEvidenceBatch,
  archiveAllUserEvidence,
  archiveEvidence,
  setFullRescanRun,
  archiveFlattenedSaars,
  artifactEvidenceReference,
  browserOrganizationScope,
  browserRootControlFilename,
  hashEvidenceContainer,
  hashEvidencePdf,
  insideActiveOrganizationFolder,
  insideOrganizationIncoming,
  insideOrganizationRework,
  insidePermanentSaarArchive,
  leaveRelabelUnrecorded,
  locateEvidenceForCheck,
  managedEvidenceDirectory,
  normalizeEvidenceDate,
  normalizeEvidenceDateBatch,
  organizationFolderNames,
  organizeEvidenceBatch,
  permanentSaarArchiveDirectory,
  processReworkRetention,
  readSaar,
  refreshEvidenceLocations,
  relabelUserArtifacts,
  resolveEvidenceCollision,
  restoreActiveArchivedEvidence,
  restoreDisabledSaarForReactivation,
  saarAccountDate,
  storeComplianceReport,
  withStorageBatchTimeout
} from './evidence-storage';
import {cleanUpArchiveRequest} from './evidence-storage-helpers';
import {outlookRequest, showOperationalError, uid, validEmail} from './page-helpers';
import {analyzeRenamerPdf} from './renamer-analysis';
import {type ReportPreset, organizationServices} from './report-presets';
const SyncReview = lazy(() => import('./components/SyncReview').then(module => ({default: module.SyncReview}))),
  DocumentRenamerModal = lazy(() =>
    import('./components/DocumentRenamerModal').then(module => ({default: module.DocumentRenamerModal}))
  ),
  SystemsModal = lazy(() => import('./components/SystemsModal').then(module => ({default: module.SystemsModal}))),
  EvidenceUnarchiveModal = lazy(() =>
    import('./components/EvidenceUnarchiveModal').then(module => ({default: module.EvidenceUnarchiveModal}))
  ),
  AddUser = lazy(() => import('./components/AddUser').then(module => ({default: module.AddUser}))),
  UserModal = lazy(() => import('./components/UserModal').then(module => ({default: module.UserModal}))),
  MessageAutomation = lazy(() =>
    import('./components/MessageAutomation').then(module => ({default: module.MessageAutomation}))
  ),
  ComplianceReportModal = lazy(() =>
    import('./components/ComplianceReportModal').then(module => ({default: module.ComplianceReportModal}))
  );
/**
 * The item at an index the caller has already shown to be in range (a progress index from mapWithConcurrency, or the
 * only item after a length check). It throws where an out-of-range read would have failed on its first property access.
 */
function itemAt<T>(items: readonly T[], index: number): T {
  const item = items[index];
  if (item === undefined) throw new Error(`Internal error: no item at index ${index} of ${items.length}.`);
  return item;
}
/** Loads the pop-up windows in the background once the page is idle, so the first open is instant without slowing startup. */
function preloadPopupWindows() {
  void import('./components/SyncReview');
  void import('./components/DocumentRenamerModal');
  void import('./components/SystemsModal');
  void import('./components/EvidenceUnarchiveModal');
  void import('./components/AddUser');
  void import('./components/UserModal');
  void import('./components/MessageAutomation');
  void import('./components/ComplianceReportModal');
}
const ColorSchemeModal = lazy(() =>
  import('./components/ColorSchemeModal').then(module => ({default: module.ColorSchemeModal}))
);
const SaarRequests = lazy(() => import('./components/SaarRequests').then(module => ({default: module.SaarRequests})));
const SaarFormSetup = lazy(() =>
  import('./components/SaarFormSetup').then(module => ({default: module.SaarFormSetup}))
);
const RestoreModal = lazy(() => import('./components/RecoveryPanel').then(module => ({default: module.RestoreModal}))),
  AuditLogModal = lazy(() =>
    import('./components/OperationalPanels').then(module => ({default: module.AuditLogModal}))
  ),
  OperatorDirectoryModal = lazy(() =>
    import('./components/OperationalPanels').then(module => ({default: module.OperatorDirectoryModal}))
  ),
  ReconciliationModal = lazy(() =>
    import('./components/OperationalPanels').then(module => ({default: module.ReconciliationModal}))
  ),
  RecoveryCenterLayer = lazy(() =>
    import('./components/OperationalPanels').then(module => ({default: module.RecoveryCenterLayer}))
  );
// The storage operations the queued file moves use (commit-preparation.ts).
const queuedMoveStorage = {
  archiveArtifactsBatch,
  artifactEvidenceReference,
  archiveEvidence,
  relabelUserArtifacts,
  restoreDisabledSaarForReactivation,
  archiveAllUserEvidence,
  locateEvidenceForCheck,
  withStorageMutationTimeout,
  editedUserEvidenceReconciliation
};
const directoryColumns = [
  ['SAAR', 'SAAR'],
  ['DoD Cyber', 'DoD Cyber Cert'],
  ['User Agreement', 'User Agreement'],
  ['8140 Memo', '8140 Cert Memo'],
  ['PRIV Training', 'Privileged User Training Cert'],
  ['DTA Training', 'DTA Training']
] as const;
const directoryPreferencesKey = 'raptor-directory-preferences-v1';
const starterSystems: SystemRecord[] = [];
const starterUsers: UserRecord[] = [];
const activeSyncJobs = new Map<string, SyncJobCheckpoint>(),
  lastResultsNoticed = new Set<string>();
export default function Home() {
  // The cast below stays: lib.dom types requestIdleCallback as always present, but some WebViews lack it.
  useEffect(() => {
    const idle = (globalThis as {requestIdleCallback?: (callback: () => void, options?: {timeout: number}) => number})
      .requestIdleCallback;
    if (idle) {
      idle(preloadPopupWindows, {timeout: 5000});
      return;
    }
    const timer = setTimeout(preloadPopupWindows, 2000);
    return () => clearTimeout(timer);
  }, []);
  const [systems, setSystems] = useState<SystemRecord[]>(starterSystems),
    [users, setUsers] = useState<UserRecord[]>(starterUsers),
    // The records as last rendered, for saves that finish after an await (SAAR request user changes).
    latestUsers = useRef(users),
    [recognitionAliases, setRecognitionAliases] = useState<RecognitionAlias[]>([]),
    [selected, setSelected] = useState(''),
    [query, setQuery] = useState(''),
    [accountFilter, setAccountFilter] = useState<AccountFilter>(defaultAccountFilter),
    [roleFilter, setRoleFilter] = useState<RoleFilter>('All roles'),
    [privTypeFilterChoice, setPrivTypeFilter] = useState('All privileged user types'),
    [orgFilterChoice, setOrgFilter] = useState('All organizations'),
    [affiliationFilterChoice, setAffiliationFilter] = useState('All affiliated organizations'),
    [statusFilter, setStatusFilter] = useState<StatusFilter>('All statuses'),
    [complianceFilter, setComplianceFilter] = useState<string>(complianceFilterAll),
    [reportPreset, setReportPreset] = useState<ReportPreset>(),
    [statusOrganization, setStatusOrganization] = useState(''),
    [artifactFilter, setArtifactFilter] = useState<ArtifactFilter>('All artifacts'),
    [directoryPageIndex, setDirectoryPageIndex] = useState(0),
    // Kept for this session only; the directory opens A-Z by name.
    [directorySort, setDirectorySort] = useState<DirectorySort>(defaultDirectorySort),
    [directoryRowsPerPage, setDirectoryRowsPerPage] = useState(defaultDirectoryPageSize),
    [visibleColumnKinds, setVisibleColumnKinds] = useState<string[]>(directoryColumns.map(([, kind]) => kind));
  const [emailFilter, setEmailFilter] = useState<EmailFilter>('All email statuses'),
    [saarFilter, setSaarFilter] = useState<SaarFilter>('All SAAR statuses');
  const directoryTable = useRef<HTMLDivElement>(null),
    directoryTopPager = useRef<HTMLDivElement>(null);
  const [handoffSaar, setHandoffSaar] = useState<File>(),
    [saarReturn, setSaarReturn] = useState<string>(),
    [closeAfterFiling, setCloseAfterFiling] = useState<string>();
  const [modal, setModal] = useState<
      | 'systems'
      | 'organizations'
      | 'contacts'
      | 'share'
      | 'organization-status'
      | 'add'
      | 'report'
      | 'messages'
      | 'user'
      | 'evidence'
      | 'renamer'
      | 'unarchive'
      | 'reconciliation'
      | 'sync-scope'
      | 'sync-review'
      | 'last-results'
      | 'restore'
      | 'audit'
      | 'operators'
      | 'colors'
      | 'saar-form'
      | 'saar-requests'
      | null
    >(null),
    [activeUser, setActiveUser] = useState<UserRecord | null>(null),
    [pendingSync, setPendingSync] = useState<PendingSync | null>(null),
    [syncOrganizations, setSyncOrganizations] = useState<string[]>([]),
    [restoreCandidates, setRestoreCandidates] = useState<RestoreCandidate[]>([]),
    [restoreLoading, setRestoreLoading] = useState(false),
    [restoreSaving, setRestoreSaving] = useState(false),
    [restoreDrill, setRestoreDrill] = useState<RestoreDrillResult | null>(null),
    [restoreDrillLoading, setRestoreDrillLoading] = useState(false),
    [auditView, setAuditView] = useState<AuditView | null>(null),
    [auditLoading, setAuditLoading] = useState(false),
    [auditError, setAuditError] = useState(''),
    [operatorDirectory, setOperatorDirectory] = useState<OperatorDirectoryEntry[]>([]),
    [operatorDirectoryLoading, setOperatorDirectoryLoading] = useState(false),
    [operatorDirectoryError, setOperatorDirectoryError] = useState(''),
    [messagePreset, setMessagePreset] = useState<NotificationState>('Missing'),
    [messageView, setMessageView] = useState<ContactView>('individual'),
    [reconciliationIssues, setReconciliationIssues] = useState<ReconciliationIssue[]>([]),
    [reconciliationLoading, setReconciliationLoading] = useState(false),
    [reconciliationError, setReconciliationError] = useState(''),
    [dark, setDark] = useState(false),
    [colorScheme, setColorScheme] = useState<ColorSchemeChoice>({id: defaultColorSchemeId}),
    [folderNames, setFolderNames] = useState<Record<string, string>>({}),
    [syncText, setSyncText] = useState<SyncButtonLabel>('Sync'),
    [hydrated, setHydrated] = useState(false);
  // Only the Add User or user window opened by File on User Record / Add User and File SAAR returns to SAAR Requests; closing it any other way forgets that.
  const [saarReturnModal, setSaarReturnModal] = useState(modal);
  if (saarReturnModal !== modal) {
    setSaarReturnModal(modal);
    if (modal !== 'user' && modal !== 'add') setSaarReturn(undefined);
  }
  const [accessMode, setAccessMode] = useState<AccessMode>('unselected'),
    [sessionState, setSessionState] = useState<'unmapped' | 'starting' | 'active' | 'idle' | 'logged-off' | 'blocked'>(
      'unmapped'
    ),
    [sessionMessage, setSessionMessage] = useState(''),
    [syncRunning, setSyncRunning] = useState(false),
    [syncScopeOpen, setSyncScopeOpen] = useState(false);
  const [operatorFullName, setOperatorFullName] = useState(() => trackerWindow().__operatorFullName ?? '');
  const {lastLogonNotice, presentLastLogon, closeLastLogon} = useLastLogonNotice(systems);
  const {
    processing,
    processingLive,
    setProcessing,
    startProcessing,
    updateProcessing,
    finishProcessing,
    failProcessing,
    operationHistory,
    clearOperationHistory
  } = useProcessingStatus();
  const [sessionChangeSummary, setSessionChangeSummary] = useState<SessionChangeSummary>({state: 'unavailable'});
  const [storageHealth, setStorageHealth] = useState<Record<string, StorageHealth>>({});
  // The last lease renewal that timed out or found the launcher busy, and the confirmed lease its grace period runs from.
  const [leaseRenewFailure, setLeaseRenewFailure] = useState<{error: unknown; confirmedAt: number | undefined} | null>(
    null
  );
  // The warning from the launcher's background Full Access check, reported with each lease renewal; null while held.
  const [fullAccessLost, setFullAccessLost] = useState<string | null>(null);
  const [reconciliationReportGenerating, setReconciliationReportGenerating] = useState(false),
    [reconciliationReportStatus, setReconciliationReportStatus] = useState(''),
    [reconciliationSavedAt, setReconciliationSavedAt] = useState(''),
    [lastResults, setLastResults] = useState<LastResultsState | null>(null);
  const [passphraseRequest, setPassphraseRequest] = useState<{
    text: string;
    resolve: (parsed: Awaited<ReturnType<typeof parseOrganizationStatusPackage>> | null) => void;
  } | null>(null);
  const [legacyRecovery, setLegacyRecovery] = useState<{
    storageId: string;
    logicalSystemId: string;
    status: LegacyWorkspaceRecoveryStatus;
  } | null>(null);
  const [readOnlyRecovery, setReadOnlyRecovery] = useState<ReadOnlyRecovery | null>(null);
  const sessionId = useRef(uid()).current,
    lastActivity = useRef(Date.now()),
    processingRunning = useRef(false),
    shutdownStarted = useRef(false),
    mappingRestoreStarted = useRef(false),
    directoryPreferencesLoaded = useRef(false),
    syncAbort = useRef<AbortController | null>(null),
    syncInProgress = useRef(false),
    leaseRenewPending = useRef(false),
    idleDisconnectPending = useRef(false),
    syncCheckpointWriteKey = useRef(''),
    pendingSyncBySystem = useRef(new Map<string, PendingSync>()),
    committedStateHashes = useRef(new Map<string, string>()),
    systemPayloadCache = useRef(new SystemCommitPayloadCache()).current,
    saveGenerations = useRef(new SaveGenerations()).current,
    publicationBySystem = useRef(new Map<string, {stateHash: string; promise: Promise<PublishResponse>}>()),
    // Background Commit: the systems whose last workspace-status offered it (until commit-start is refused), and the
    // systems whose lease a job holds.
    backgroundCommitOffered = useRef(new Set<string>()),
    commitHandedOff = useRef(new Set<string>()),
    syncReviewBases = useRef(new Map<string, Promise<string>>()).current,
    syncReviewWrites = useRef(createKeyedSerialQueue()).current;
  useEffect(
    () =>
      installGlobalErrorReporting(async (context, error) => {
        await reportOperationalError(context, error, trackerWindow().__activeSystemId, {audit: false});
      }),
    []
  );
  useEffect(() => {
    queueMicrotask(() => {
      try {
        localStorage.removeItem('isut-data-v2');
        setDark(localStorage.getItem('isut-theme') === 'dark');
        setColorScheme(storedColorSchemeChoice(key => localStorage.getItem(key)));
        const raw = localStorage.getItem(directoryPreferencesKey);
        const value = raw ? storedDirectoryPreferences(JSON.parse(raw)) : null;
        if (value) {
          const text = (key: string, fallback: string) =>
            typeof value[key] === 'string' && String(value[key]).length <= 400 ? String(value[key]) : fallback;
          // Fixed-choice filters restore only a choice that still exists; anything else returns to its default.
          const fixed = restoredFixedDirectoryFilters(value);
          setAccountFilter(fixed.accountFilter);
          setEmailFilter(fixed.emailFilter);
          setSaarFilter(fixed.saarFilter);
          setOrgFilter(text('orgFilter', 'All organizations'));
          setAffiliationFilter(text('affiliationFilter', 'All affiliated organizations'));
          setRoleFilter(fixed.roleFilter);
          setPrivTypeFilter(text('privTypeFilter', 'All privileged user types'));
          setStatusFilter(fixed.statusFilter);
          setArtifactFilter(fixed.artifactFilter);
          setDirectoryRowsPerPage(directoryPageSize(Number(value.rowsPerPage)));
          const allowed = new Set<string>(directoryColumns.map(([, kind]) => kind)),
            columns = Array.isArray(value.visibleColumnKinds)
              ? value.visibleColumnKinds.filter((item): item is string => typeof item === 'string' && allowed.has(item))
              : [];
          if (columns.length) setVisibleColumnKinds(Array.from(new Set(columns)));
        }
      } catch {}
      directoryPreferencesLoaded.current = true;
      setHydrated(true);
    });
  }, []);
  useEffect(() => {
    if (!hydrated || !directoryPreferencesLoaded.current) return;
    try {
      localStorage.setItem(
        directoryPreferencesKey,
        JSON.stringify({
          accountFilter,
          emailFilter,
          saarFilter,
          orgFilter: orgFilterChoice,
          affiliationFilter: affiliationFilterChoice,
          roleFilter,
          privTypeFilter: privTypeFilterChoice,
          statusFilter,
          artifactFilter,
          rowsPerPage: directoryRowsPerPage,
          visibleColumnKinds
        })
      );
    } catch {}
  }, [
    hydrated,
    accountFilter,
    emailFilter,
    saarFilter,
    orgFilterChoice,
    affiliationFilterChoice,
    roleFilter,
    privTypeFilterChoice,
    statusFilter,
    artifactFilter,
    directoryRowsPerPage,
    visibleColumnKinds
  ]);
  useEffect(() => {
    if (!hydrated || !trackerWindow().__portableHost) return;
    return startPortablePresenceHeartbeat(() => launcherPost('/api/presence', true));
  }, [hydrated]);
  useEffect(() => {
    const systemId = trackerWindow().__activeSystemId;
    if (!systemId || !processing) return;
    const root = rootFor(systemId),
      job = activeSyncJobs.get(systemId);
    if (!root || !job) return;
    const stage = syncStageForProgress(job.stage, processing, !!pendingSync);
    const next = advanceSyncJob(
        job,
        stage,
        processing.detail ?? processing.phase,
        processing.processed ?? 0,
        processing.total ?? 0
      ),
      key = `${systemId}:${next.stage}:${next.processed}:${next.total}:${next.message}`;
    if (key === syncCheckpointWriteKey.current) return;
    syncCheckpointWriteKey.current = key;
    activeSyncJobs.set(systemId, next);
    const timer = window.setTimeout(() => void persistSyncJob(root, next).catch(() => undefined), 250);
    return () => window.clearTimeout(timer);
  }, [processing, pendingSync]);
  useEffect(() => {
    const systemId = selected,
      root = rootFor(systemId);
    if (!hydrated || !systemId || !root || sessionState !== 'active') return;
    void readSyncJob(root)
      .then(job => {
        if (!job || !job.recoverable || activeSyncJobs.has(systemId)) return;
        activeSyncJobs.set(systemId, job);
        setSessionMessage(
          current =>
            current ||
            `The last Sync stopped during ${job.stage}. Run Sync again: it finishes any file changes that were cut off and reuses the files it had already checked. Full Rescan checks every file again.`
        );
      })
      .catch(() => undefined);
  }, [hydrated, selected, sessionState]);
  // Reopens the saved Sync review only while the records still match the ones it was built from.
  useEffect(() => {
    if (hydrated && sessionState === 'active' && accessModeCanWrite(accessMode))
      void loadLastResults(selected, true).catch(() => undefined);
    // eslint-disable-next-line react-hooks/exhaustive-deps -- loadLastResults is redefined every render; as a dependency it would reload the saved review on every render
  }, [hydrated, selected, sessionState, accessMode]);
  async function loadLastResults(systemId: string, announce: boolean) {
    const root = rootFor(systemId),
      request = outlookRequest(systemId);
    if (!systemId || !root || !isPortableRoot(root) || !request) return;
    let saved = await readLastResults(request, systemId, root.systemId);
    const inMemory = pendingSyncBySystem.current.has(systemId),
      syncCurrent =
        !!saved.sync &&
        (inMemory ||
          (await recordsFingerprint(systems, users, recognitionAliases, systemId, sha256Hex)) ===
            saved.sync.baseStateHash);
    if (saved.sync && syncCurrent && !inMemory) {
      const review = restoredSyncReview(saved.sync, root, saveGenerations.current(systemId));
      syncReviewBases.set(systemId, Promise.resolve(saved.sync.baseStateHash));
      pendingSyncBySystem.current.set(systemId, review);
      setPendingSync(review);
    }
    let stale = '';
    // Only while the records the review was built from are loaded, and no Sync has started since.
    if (
      !syncCurrent &&
      accessModeCanWrite(accessMode) &&
      systems.some(item => item.id === systemId) &&
      !syncInProgress.current &&
      !pendingSyncBySystem.current.has(systemId)
    )
      ({saved, notice: stale} = await withoutStaleSyncReview(request, saved));
    setLastResults({...saved, syncCurrent, systemId});
    if (stale) notify(stale, 'warning', staleSyncReviewTitle);
    const key = `${systemId}:${saved.sync?.savedAtUtc}:${saved.reconciliation?.savedAtUtc}`,
      message = announce && !inMemory ? lastResultsNotice(saved, syncCurrent) : '';
    if (message && !lastResultsNoticed.has(key)) {
      lastResultsNoticed.add(key);
      notify(message, 'info', 'Saved Results Available');
    }
  }
  // keepBase: save the open review again with the records fingerprint it was first saved with (a move to New SAARs
  // changes no records), never one of the current records, which may have changed since the review was built.
  // Resolves to the error when that failed. Queued, so a review saved late never comes back after it was cleared.
  const rememberSyncReview = (
    systemId: string,
    review: PendingSync | null,
    baseSystems: SystemRecord[] = [],
    baseUsers: UserRecord[] = [],
    keepBase = false
  ) => {
    const request = outlookRequest(systemId),
      previous = syncReviewBases.get(systemId),
      base =
        request && review
          ? (keepBase && previous) ||
            recordsFingerprint(baseSystems, baseUsers, recognitionAliases, systemId, sha256Hex)
          : undefined;
    if (base) syncReviewBases.set(systemId, base);
    else syncReviewBases.delete(systemId);
    return syncReviewWrites(systemId, async () => {
      if (!request) return;
      if (!review || !base) return clearLastResult(request, 'sync');
      const saved = savedSyncReview(review, await base, currentActor());
      await saveLastResult(request, saved);
      setLastResults(current => current && {...current, sync: saved, syncCurrent: true});
    }).catch((error: unknown) => {
      if (!review && previous && !syncReviewBases.has(systemId)) syncReviewBases.set(systemId, previous);
      return {error};
    });
  };
  // The review ends without Apply, and with its saved copy the hold on its run's file moves.
  const dropSyncReview = (systemId: string) => {
    pendingSyncBySystem.current.delete(systemId);
    setPendingSync(current => (current?.systemId === systemId ? null : current));
    void rememberSyncReview(systemId, null);
  };
  // Sync review's Move to New SAARs folder: local moves only; the moved rows leave the review and its saved copy.
  async function moveSaarReturnsToNewSaars(review: PendingSync, items: SyncSaarReturn[]) {
    const request = outlookRequest(review.systemId);
    if (!request) return;
    try {
      const result = await moveSyncSaarReturns(request, items),
        moved = new Set(result.movedIds);
      if (result.leaseLost && !moved.size && !result.failures.length) throw result.leaseLost.error;
      if (moved.size) {
        const next = {...review, saarRequestReturns: review.saarRequestReturns?.filter(item => !moved.has(item.id))};
        pendingSyncBySystem.current.set(review.systemId, next);
        setPendingSync(current => (current?.systemId === review.systemId ? next : current));
        void rememberSyncReview(review.systemId, next, review.systems, review.users, true);
      }
      notify(
        syncSaarMoveMessage(result),
        result.failures.length || result.leaseLost ? 'warning' : 'success',
        'Move to New SAARs Folder'
      );
      if (result.leaseLost)
        void reportOperationalError('Move to New SAARs folder stopped.', result.leaseLost.error, review.systemId, {
          audit: false
        }).catch(() => undefined);
    } catch (error) {
      await showOperationalError('Move to New SAARs folder failed.', error, review.systemId, {audit: false});
    }
  }
  async function discardLastResult(kind: LastResultKind) {
    const request = outlookRequest(effectiveSelected);
    try {
      if (request) await clearLastResult(request, kind);
    } catch (error) {
      await showOperationalError('The saved results could not be discarded.', error, effectiveSelected, {audit: false});
      return;
    }
    setLastResults(current => current && {...current, [kind]: null});
  }
  // A renewal that timed out or found the launcher busy ends Full Access once the grace period after the last lease
  // the launcher accepted runs out, so the page never claims Full Access after the launcher could have dropped it.
  useEffect(() => {
    if (!leaseRenewFailure || sessionState !== 'active' || accessMode !== 'full') return;
    const systemId = trackerWindow().__activeSystemId,
      root = rootFor(systemId);
    if (!systemId || !root) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const check = () => {
      // Sync and publication keep launcher requests running, which keeps the lease, as the renewal tick assumes.
      // Check again shortly so Full Access still ends once they finish, even if no renewal answers.
      if (syncInProgress.current || publicationBySystem.current.has(systemId)) {
        timer = setTimeout(check, 1000);
        return;
      }
      // A lease the launcher accepted since the failure (a later renewal, a renewal before a save, or a reconnect after
      // a block or disconnect) supersedes it, so it never ends a later Full Access session.
      if (leaseRenewFailureSuperseded(leaseRenewFailure.confirmedAt, leaseConfirmedAtMs(root, sessionId))) {
        setLeaseRenewFailure(null);
        return;
      }
      const remaining = leaseRenewGraceRemainingMs(leaseRenewFailure.confirmedAt, Date.now());
      if (remaining > 0) {
        timer = setTimeout(check, remaining);
        return;
      }
      syncAbort.current?.abort();
      void reportOperationalError('Full Access could not be renewed.', leaseRenewFailure.error, systemId, {
        audit: false
      }).then(reported => setSessionMessage(reported.message));
      setLeaseRenewFailure(null);
      setSessionState('blocked');
    };
    timer = setTimeout(check, leaseRenewGraceRemainingMs(leaseRenewFailure.confirmedAt, Date.now()));
    return () => clearTimeout(timer);
  }, [leaseRenewFailure, accessMode, sessionId, sessionState]);
  // The state values in this dependency list intentionally refresh the lease timer's backup snapshot.
  useEffect(() => {
    trackerWindow().__trackerSessionId = sessionId;
    trackerWindow().__trackerAccessMode = accessMode;
    const activity = () => {
      if (sessionState === 'active') lastActivity.current = Date.now();
    };
    document.addEventListener('pointerdown', activity);
    document.addEventListener('keydown', activity);
    document.addEventListener('wheel', activity, {passive: true});
    const protectedOperationActive = (systemId: string) =>
      syncInProgress.current || publicationBySystem.current.has(systemId);
    const timer = setInterval(() => {
      const systemId = trackerWindow().__activeSystemId;
      if (!systemId || sessionState !== 'active') return;
      const root = rootFor(systemId),
        protectedWork = protectedOperationActive(systemId),
        idleBusy = idleClockBusy(protectedWork, processingRunning.current, activePortableStorageRequests.size);
      lastActivity.current = idleActivityTime(lastActivity.current, idleBusy, Date.now());
      if (sessionIdleExpired(Date.now(), lastActivity.current, idleBusy, idleTimeoutMs)) {
        if (!idleDisconnectPending.current) void disconnectForInactivity(systemId, root);
        return;
      }
      if (!root || accessMode !== 'full' || leaseRenewPending.current || protectedWork) return;
      // After commit-start the job holds the lease, so lease-renew answering false means handed off, not Full Access
      // lost: this session does not renew it until the job ends.
      if (commitHandedOff.current.has(systemId)) return;
      leaseRenewPending.current = true;
      void renewOrReacquireLease(root, sessionId)
        .then(result => {
          if (!result.acquired) {
            if (protectedOperationActive(systemId)) return;
            syncAbort.current?.abort();
            const holder = leaseHolderMessage(result);
            setSessionMessage(`${holder} Reconnect to continue.`);
            setSessionState('blocked');
            void reportOperationalError(
              'Full Access could not be renewed.',
              new SessionLeaseLostError(holder),
              systemId,
              {
                audit: false
              }
            );
          } else {
            setLeaseRenewFailure(null);
            setFullAccessLost(fullAccessLostWarning(lastFullAccessWatch(root, sessionId)));
          }
        })
        .catch(async error => {
          if (protectedOperationActive(systemId)) return;
          // A renewal that timed out or found the launcher busy is retried on the next tick while the launcher still
          // holds the lease; the launcher checks the lease again before every save.
          const confirmedAt = leaseConfirmedAtMs(root, sessionId);
          if (!leaseRenewalFailureBlocks(error, confirmedAt, Date.now())) {
            setLeaseRenewFailure({error, confirmedAt});
            return;
          }
          syncAbort.current?.abort();
          const reported = await reportOperationalError('Full Access could not be renewed.', error, systemId, {
            audit: false
          });
          setSessionMessage(reported.message);
          setSessionState('blocked');
        })
        .finally(() => {
          leaseRenewPending.current = false;
        });
    }, leaseRenewMs);
    return () => {
      document.removeEventListener('pointerdown', activity);
      document.removeEventListener('keydown', activity);
      document.removeEventListener('wheel', activity);
      clearInterval(timer);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- disconnectForInactivity is redefined every render; as a dependency it would restart the idle and lease timers on every render
  }, [accessMode, sessionId, sessionState, systems, users]);
  // A Full Access loss warning belongs to the session that had it: leaving Full Access or the active session clears it,
  // so a later Full Access session starts without it (adjusting state during render, as React recommends).
  const fullAccessActive = accessMode === 'full' && sessionState === 'active',
    [fullAccessWasActive, setFullAccessWasActive] = useState(fullAccessActive);
  if (fullAccessWasActive !== fullAccessActive) {
    setFullAccessWasActive(fullAccessActive);
    if (!fullAccessActive) setFullAccessLost(null);
  }
  // Processing time never counts as idle time: the idle clock restarts when a long process finishes.
  useEffect(() => {
    const running = processing?.state === 'running';
    if (processingRunning.current && !running) lastActivity.current = Date.now();
    processingRunning.current = running;
  }, [processing]);
  // This effect intentionally runs once after hydration. It restores mappings and records only;
  // Sync remains an explicit operator action. Full Access is activated only after database,
  // backup, and audit integrity pass the startup health check.
  useEffect(() => {
    if (!hydrated || accessMode === 'unselected' || !trackerWindow().__portableHost || mappingRestoreStarted.current)
      return;
    mappingRestoreStarted.current = true;
    void (async () => {
      const headers = launcherHeaders();
      // R.A.P.T.O.R. keeps one system; the launcher reports, once, any extra folders an older workstation had mapped.
      const noticeDroppedMappings = (cached: {
        droppedMappings?: string[] | undefined;
        otherLocalCopy?: string | undefined;
      }) => {
        replaceNotice(changedLocalCopyNotice(cached.otherLocalCopy), 'error', 'Second Local Copy');
        if (cached.droppedMappings?.length)
          notify(droppedMappingsNotice(cached.droppedMappings), 'info', 'One Information System');
      };
      const readMappings = async (localOnly: boolean) => {
        const response = await fetch(
          `/api/mappings?mode=${encodeURIComponent(accessMode)}${localOnly ? '&local=1' : ''}`,
          {credentials: 'same-origin', cache: 'no-store', headers}
        );
        if (!response.ok)
          throw new Error(localOnly ? 'The local copy could not be read.' : 'Saved folder mappings could not be read.');
        return decodeJsonResponse(response, 'Saved mappings', decodeCachedMappingResponse, 100 * 1024 * 1024);
      };
      const applyMappings = (cached: {lastSystemId?: string | undefined; mappings?: CachedMapping[] | undefined}) => {
        const nextSystems: SystemRecord[] = [],
          nextUsers: UserRecord[] = [],
          nextAliases: RecognitionAlias[] = [],
          names: Record<string, string> = {};
        for (const mapping of cached.mappings ?? []) {
          const normalized = decodeTrackerManifest(mapping.manifest);
          if (!normalized || normalized.systems.length !== 1 || normalized.systems[0]?.id !== mapping.systemId)
            continue;
          const clean = stripDemoData(normalized),
            stored = clean.systems[0];
          if (!stored) continue;
          nextSystems.push(stored);
          nextUsers.push(...clean.users.filter(user => user.systemId === stored.id));
          nextAliases.push(...clean.recognitionAliases.filter(alias => alias.systemId === stored.id));
          const root: PortableRoot = {kind: 'portable', systemId: mapping.storageId, name: mapping.folderName};
          systemRoots().set(stored.id, root);
          names[stored.id] = mapping.folderName;
        }
        if (!nextSystems.length) return null;
        const target =
          nextSystems.find(system => system.id === cached.lastSystemId && !system.archived)?.id ??
          nextSystems.find(system => !system.archived)?.id ??
          '';
        setSystems(nextSystems);
        setUsers(nextUsers);
        setRecognitionAliases(nextAliases);
        setFolderNames(names);
        setSelected(target);
        if (target) {
          trackerWindow().__activeSystemId = target;
          void flushPendingErrorReports(target);
        }
        return {
          nextSystems,
          target,
          root: target ? rootFor(target) : undefined,
          cachedAtUtc: (cached.mappings ?? [])
            .map(item => item.cachedAtUtc)
            .filter(Boolean)
            .sort()
            .at(-1)
        };
      };
      let localResult: ReturnType<typeof applyMappings> = null,
        restoredFromShared = false;
      try {
        const localMappings = await readMappings(true);
        noticeDroppedMappings(localMappings);
        localResult = applyMappings(localMappings);
        if (localResult?.target) {
          setSessionState(accessMode === 'read-only' ? 'active' : 'starting');
          lastActivity.current = Date.now();
          setSessionMessage(
            accessMode === 'read-only'
              ? 'Showing the local copy while the records in the system folder are refreshed in the background.'
              : 'Showing the local copy while the system folder is checked…'
          );
          setStorageHealth(
            Object.fromEntries(
              localResult.nextSystems.map(item => [
                item.id,
                {
                  status: 'checking',
                  message: `Local copy loaded${localResult?.cachedAtUtc ? ` from ${localResult.cachedAtUtc}` : ''}. Checking the records in the system folder…`
                }
              ])
            )
          );
        }
      } catch {
        /* A missing local cache is normal on first use. */
      }
      try {
        // The protected cache identifies the active mapping without touching every saved
        // share. Only a first-time workstation falls back to the all-mapping bootstrap.
        const sharedMappings = localResult ? undefined : await readMappings(false);
        if (sharedMappings) noticeDroppedMappings(sharedMappings);
        const restored = localResult ?? (sharedMappings ? applyMappings(sharedMappings) : null);
        restoredFromShared = !localResult;
        if (!restored?.target || !restored.root) {
          if (localResult?.target) {
            await activateReadOnlyRecovery(
              localResult.target,
              'The saved system folder could not be reopened.',
              new Error('The system folder is unavailable.'),
              'The system folder cannot be reached. The local copy is available in Read-Only Access.',
              'Showing the local copy; the system folder cannot be checked.'
            );
          }
          return;
        }
        const {target, root} = restored,
          times = startupCheckTimer();
        // Only the Sync scope uses the list. Full Access reads it after the notice; a failure there ends in Read-Only.
        let organizationsFailed = false;
        const loadOrganizations = async () => {
          try {
            setSyncOrganizations(await organizationFolderNames(root));
          } catch (error) {
            organizationsFailed = true;
            throw error;
          }
        };
        if (accessMode === 'read-only') {
          await loadOrganizations();
          try {
            if (!restoredFromShared) {
              const shared = await readManifestAfterStorageSettles(root);
              if (shared) await applyVerifiedSystemManifest(target, shared);
            }
            presentLastLogon(await readLastLogon(root), target, restored.nextSystems);
            lastActivity.current = Date.now();
            setSessionState('active');
            setSessionMessage('');
            setStorageHealth(current => ({
              ...current,
              [target]: {
                status: 'healthy',
                message: 'Read-Only status refreshed from the records in the system folder.'
              }
            }));
            warnAuditFailure(
              await appendAudit('READ-ONLY SESSION START: selected saved folder mapping restored and refreshed', target)
            );
          } catch (error) {
            if (!localResult) throw error;
            const reported = await reportOperationalError(
              'Read-Only refresh from the system folder failed.',
              error,
              target,
              {
                audit: false,
                fallback: 'Refresh from the system folder failed.'
              }
            );
            setSessionState('active');
            setSessionMessage(`The local copy remains available in Read-Only Access. ${reported.message}`);
            updateHealth(target, {
              status: 'error',
              message: 'Showing the local copy; select Try to Reconnect when the system folder responds.'
            });
          }
          return;
        }
        const startupLease = await times.fullAccess(acquireLeaseOrTakeOver(root, sessionId));
        if (!startupLease.acquired) {
          await loadOrganizations();
          const holder = leaseHolderMessage(startupLease),
            error = new SessionLeaseLostError(holder);
          presentLastLogon(await readLastLogon(root).catch(() => emptyLastLogonRecord()), target, restored.nextSystems);
          await activateReadOnlyRecovery(
            target,
            'Full Access is in use by another operator.',
            error,
            `${holder} The local copy is available in Read-Only Access.`,
            `${holder} Read-Only status remains available.`
          );
          warnAuditFailure(
            await appendAudit(
              'READ-ONLY SESSION START: Full Access was requested, but another operator owns the exclusive editor lease',
              target
            )
          );
          return;
        }
        try {
          updateHealth(target, {
            status: 'checking',
            message: 'Checking records, backup, and audit log…'
          });
          const verification = await times.check(verifyMappedStorageHealth(root, target, true, true));
          if (verification.manifest) await applyVerifiedSystemManifest(target, verification.manifest);
          recordVerificationRecovery(target, verification);
          presentLastLogon(verification.lastLogon, target, restored.nextSystems);
          await loadOrganizations();
          lastActivity.current = Date.now();
          setSessionState('active');
          setSessionMessage(verificationSessionNotice(verification));
          setStorageHealth(current => ({
            ...current,
            [target]: {
              status: 'healthy',
              lastSaved: verification.saved,
              lastBackup: verification.backup,
              message: `Records, backup ${verification.filename} and ${verification.auditEntries} audit-log entries checked at start-up.${verification.checksumInitialized ? ' First check recorded for these older records.' : ''}${verification.backupRecoveryWarning ? ` ${verification.backupRecoveryWarning}` : ''}${times.statusNote(verification)}`
            }
          }));
          warnAuditFailure(
            await appendAudit(
              `FULL ACCESS SESSION START: startup health verified; manifest SHA-256 ${verification.manifestSha256}; selected saved folder mapping restored${times.auditSuffix(verification)}`,
              target
            )
          );
        } catch (error) {
          if (organizationsFailed) {
            await releaseLease(root, sessionId);
            return organizationListRecovery(error, target, reportOperationalError, activateReadOnlyRecovery);
          }
          if (await offerLegacyWorkspaceRecovery(error, root, target, 'Startup storage verification failed.')) return;
          await releaseLease(root, sessionId);
          const reported = await reportOperationalError('Startup storage verification failed.', error, target, {
            audit: false
          });
          await activateReadOnlyRecovery(
            target,
            'Startup storage verification failed.',
            error,
            `Full Access was not opened because the start-up check failed. Read-Only Access remains available. ${reported.message}`,
            reported.detail
          );
        }
      } catch (error) {
        if (localResult?.target) {
          const reported = await reportOperationalError(
            'Shared storage verification failed.',
            error,
            localResult.target,
            {audit: false}
          );
          await activateReadOnlyRecovery(
            localResult.target,
            'Shared storage verification failed.',
            error,
            `The system folder could not be checked. The local copy is available in Read-Only Access. ${reported.message}`,
            reported.detail
          );
          return;
        }
        const reported = await reportOperationalError('Saved folder mapping restoration failed.', error);
        setSessionMessage(reported.message);
      }
    })();
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the restore helpers are redefined every render; as dependencies they would re-run the folder restore on every render
  }, [accessMode, hydrated, sessionId]);
  // Persist only the actively leased system.
  useEffect(() => {
    if (!automaticSaveAllowed(hydrated, sessionState, syncRunning, accessMode)) return;
    const systemId = selected || trackerWindow().__activeSystemId,
      root = rootFor(systemId);
    if (!systemId || !root) return;
    let cancelled = false,
      timer: number | undefined;
    const save = async (attempt = 0) => {
      try {
        await writeSystemManifest(root, systemId, systems, users);
        if (!cancelled) setSessionMessage(current => (current.startsWith('Automatic save is waiting') ? '' : current));
      } catch (error) {
        if (cancelled) return;
        if (error instanceof PortableStorageBusyError) {
          setSessionMessage(
            'Automatic save is waiting for another storage operation to finish. You still have Full Access.'
          );
          updateHealth(systemId, {
            status: 'checking',
            message: 'Automatic save is waiting for the current storage operation to finish.'
          });
          if (attempt < 12) {
            timer = window.setTimeout(() => void save(attempt + 1), 5000);
            return;
          }
          await reportOperationalError('Automatic save waited one minute and did not run.', error, systemId);
          updateHealth(systemId, {
            status: 'error',
            message:
              'Automatic save has not run yet. Your next record change or shutdown will retry it. Full Access is still active.'
          });
          return;
        }
        const reported = await reportOperationalError('Automatic save failed.', error, systemId);
        setSessionMessage(reported.message);
        setSessionState('blocked');
      }
    };
    // Coalesce rapid edits; explicit operations still save immediately.
    void launcherPost('/api/backup-dirty', true);
    timer = window.setTimeout(() => void save(), backgroundSaveDebounceMs);
    return () => {
      cancelled = true;
      if (timer !== undefined) window.clearTimeout(timer);
    };
    // writeSystemManifest is component-scoped; the explicit state inputs below define when a background save is required.
    // eslint-disable-next-line react-hooks/exhaustive-deps -- writeSystemManifest is redefined every render; as a dependency it would schedule an automatic save on every render
  }, [accessMode, hydrated, systems, users, recognitionAliases, sessionState, selected, syncRunning]);
  useEffect(() => {
    if (hydrated)
      try {
        localStorage.setItem('isut-theme', dark ? 'dark' : 'light');
      } catch {}
  }, [dark, hydrated]);
  // The color scheme recolors the brand ramps in globals.css; it is a display preference kept like Dark Mode.
  // The saved scheme is applied before the first paint, so the original colors never flash; after that the choice drives it.
  useLayoutEffect(() => {
    try {
      applyColorScheme(
        resolveColorScheme(storedColorSchemeChoice(key => localStorage.getItem(key))),
        document.documentElement
      );
    } catch {}
  }, []);
  useLayoutEffect(() => {
    latestUsers.current = users;
  }, [users]);
  useLayoutEffect(() => {
    try {
      if (localStorage.getItem('isut-theme') === 'dark') document.querySelector('main.app')?.classList.add('dark');
    } catch {}
  }, []);
  useEffect(() => {
    if (!hydrated) return;
    applyColorScheme(resolveColorScheme(colorScheme), document.documentElement);
    try {
      localStorage.setItem(colorSchemeStorageKey, JSON.stringify(colorScheme));
    } catch {}
  }, [colorScheme, hydrated]);
  // Register each system's time zone before any status is computed from these systems.
  const systemsById = useMemo(() => {
      registerSystemTimeZones(systems);
      return new Map(systems.map(item => [item.id, item]));
    }, [systems]),
    effectiveSelected = systems.some(s => s.id === selected && !s.archived)
      ? selected
      : (systems.find(s => !s.archived)?.id ?? selected),
    system = systemsById.get(effectiveSelected),
    systemUsers = useMemo(() => users.filter(u => u.systemId === effectiveSelected), [users, effectiveSelected]),
    orgs = useMemo(() => Array.from(new Set(systemUsers.map(u => u.organization))).sort(), [systemUsers]),
    affiliatedOrganizations = useMemo(
      () =>
        normalizeAffiliatedOrganizations(systemUsers.flatMap(u => u.affiliatedOrganizations)).sort((a, b) =>
          a.localeCompare(b)
        ),
      [systemUsers]
    ),
    privilegedTypes = useMemo(
      () => normalizePrivilegedTypes(systemUsers.flatMap(u => u.privilegedTypes)).sort(),
      [systemUsers]
    );
  // Evidence already recorded for a user stays accepted; Sync applies the digital-signature rule only to new User Agreements and 8140 Cert Memos.
  const recordedEvidence = useMemo(() => recordedEvidenceKeys(users), [users]);
  // Recorded .pdf files are read on every Sync so a "Changed since recorded" row keeps coming back until resolved.
  const recordedPdfs = useMemo(() => recordedPdfRecheckKeys(users), [users]);
  // What each file's content check learned during the current Sync, so its analysis does not read the same file from the share again.
  const syncDigests = useRef(createSyncDigests());
  /** A SAAR's fields from this Sync's content check when they are known; otherwise the file is read as before. */
  const readSaarOnce = async (
    evidence: {ref: EvidenceHandle; path: string; size?: number | undefined; lastModifiedUnixMs?: number | undefined},
    signal: AbortSignal,
    recover: boolean
  ) => {
    const digest = syncDigests.current.find(evidence),
      known =
        digest?.saarFields && !digest.encryptedPdf
          ? saarReadFromFields(digest.saarFields, digest.pdfName, recover)
          : undefined;
    return known ?? readSaar(evidence.ref, signal, recover);
  };
  /** A PDF's content hash from this Sync's content check when it is known; otherwise the file is read and hashed. */
  const hashPdfOnce = async (
    item: {
      ref: EvidenceHandle;
      path: string;
      filename: string;
      size?: number | undefined;
      lastModifiedUnixMs?: number | undefined;
    },
    signal: AbortSignal
  ) => syncDigests.current.find(item)?.pdfSha256 ?? hashEvidencePdf(item.ref, item.filename, signal);
  // Filters are remembered across systems; one the selected system does not offer (another system's organization)
  // counts as "All" here, so the Directory never empties under a filter its lists cannot show.
  const orgFilter =
      orgFilterChoice === 'All organizations' || orgs.includes(orgFilterChoice) ? orgFilterChoice : 'All organizations',
    affiliationFilter =
      affiliationFilterChoice === 'All affiliated organizations' ||
      affiliatedOrganizations.some(
        value => value.localeCompare(affiliationFilterChoice, undefined, {sensitivity: 'accent'}) === 0
      )
        ? affiliationFilterChoice
        : 'All affiliated organizations',
    privTypeFilter =
      privTypeFilterChoice === 'All privileged user types' ||
      privilegedTypes.some(type => privilegedTypeMatches(type, privTypeFilterChoice))
        ? privTypeFilterChoice
        : 'All privileged user types';
  const recoveryRoot = rootFor(effectiveSelected),
    recoveryRequest =
      recoveryRoot && isPortableRoot(recoveryRoot)
        ? (action: string, init?: RequestInit) => portableRequest(recoveryRoot, action, init)
        : undefined;
  const recovery = useRecoveryCenter({
    request: recoveryRequest,
    system: system ? {id: system.id, name: system.name} : undefined,
    canWrite: accessModeCanWrite(accessMode) && sessionState === 'active',
    operator: currentActor(),
    applicationVersion,
    ruleSetVersion: complianceRuleSetVersion,
    onManifestRestored: value => applyVerifiedSystemManifest(effectiveSelected, value),
    onMoveRetargeted: async (from, to, hashes) => {
      const next = retargetInSystem(users, effectiveSelected, own => retargetArtifactPath(own, from, to, hashes));
      if (next === users || !recoveryRoot) return;
      await writeSystemManifest(recoveryRoot, effectiveSelected, systems, next);
      setUsers(next);
    },
    onAudit: async action => warnAuditFailure(await appendAudit(action, effectiveSelected)),
    onError: async (context, error, fallback) =>
      (await reportOperationalError(context, error, effectiveSelected, {audit: false, fallback})).message
  });
  const health = storageHealth[effectiveSelected] ?? {status: rootFor(effectiveSelected) ? 'healthy' : 'unmapped'},
    snapshotView = isOfflineSnapshotSystem(effectiveSelected);
  async function saveOperatorIdentity(value: string) {
    const validation = validateOperatorFullName(value);
    if (!validation.valid) throw new Error(validation.error);
    if (!trackerWindow().__portableHost) {
      trackerWindow().__operatorFullName = validation.value;
      setOperatorFullName(validation.value);
      return;
    }
    const response = await fetch('/api/operator-profile', {
      method: 'POST',
      credentials: 'same-origin',
      cache: 'no-store',
      headers: launcherHeaders({'Content-Type': 'application/json'}),
      body: JSON.stringify({fullName: validation.value})
    });
    if (!response.ok)
      throw new Error((await response.text()).slice(0, 500) || 'Your operator name could not be saved.');
    const result = await decodeJsonResponse(response, 'Operator profile', decodeOperatorProfileResponse);
    if (result.user !== trackerWindow().__windowsUser || result.fullName !== validation.value)
      throw new Error('Your operator name could not be confirmed. Try again.');
    trackerWindow().__operatorFullName = result.fullName;
    setOperatorFullName(result.fullName);
  }
  async function chooseAccessMode(mode: Exclude<AccessMode, 'unselected'>) {
    try {
      await openLauncherSession(mode);
      trackerWindow().__trackerAccessMode = mode;
      lastActivity.current = Date.now();
      setAccessMode(mode);
      setSessionMessage('');
    } catch (error) {
      const reported = await reportOperationalError(
        'Access mode selection failed.',
        error,
        trackerWindow().__activeSystemId,
        {audit: false, fallback: 'The selected access could not be opened.'}
      );
      setSessionMessage(reported.message);
      setSessionState('blocked');
    }
  }
  async function switchAccessMode() {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (sessionState !== 'active' || accessMode === 'unselected' || syncRunning || !root) return;
    setSessionState('starting');
    setSessionMessage(
      accessMode === 'full' ? 'Saving changes and switching to Read-Only Access…' : 'Opening Full Access…'
    );
    if (accessMode === 'full')
      try {
        const published = publishWarnings(await publishSystemWorkspace(root, systemId, systems, users));
        await downgradeLauncherSession();
        trackerWindow().__trackerAccessMode = 'read-only';
        setAccessMode('read-only');
        lastActivity.current = Date.now();
        setSessionState('active');
        setSessionMessage(`Read-Only Access is active. You can look up status; changes are off.${published.message}`);
        warnAuditFailure(
          await appendAudit(
            `ACCESS MODE SWITCH: Full Access changed to Read-Only Access after verified publication and editor-lease release${published.auditSuffix}`,
            systemId
          )
        );
        return;
      } catch (error) {
        const reported = await reportOperationalError('Switch to Read-Only Access failed.', error, systemId, {
          audit: false
        });
        setSessionMessage(reported.message);
        setSessionState('active');
        return;
      }
    try {
      await upgradeLauncherSession();
      trackerWindow().__trackerAccessMode = 'full';
      const lease = await acquireLeaseOrTakeOver(root, sessionId);
      if (!lease.acquired) throw new SessionLeaseLostError(leaseHolderMessage(lease));
      try {
        const verification = await verifyMappedStorageHealth(root, systemId, true, true);
        if (verification.manifest) await applyVerifiedSystemManifest(systemId, verification.manifest);
        recordVerificationRecovery(systemId, verification);
        updateHealth(systemId, {
          status: 'healthy',
          lastSaved: verification.saved,
          lastBackup: verification.backup,
          message: 'Checks passed. You have Full Access; other operators cannot edit while you hold it.'
        });
      } catch (error) {
        if (
          await offerLegacyWorkspaceRecovery(
            error,
            root,
            systemId,
            'Switch to Full Access storage verification failed.'
          )
        )
          return;
        await releaseLease(root, sessionId).catch(() => undefined);
        throw error;
      }
      setAccessMode('full');
      setReadOnlyRecovery(null);
      lastActivity.current = Date.now();
      setSessionState('active');
      setSessionMessage('');
      warnAuditFailure(
        await appendAudit(
          'ACCESS MODE SWITCH: Read-Only Access changed to Full Access after integrity verification and exclusive editor-lease acquisition',
          systemId
        )
      );
    } catch (error) {
      // Another operator having Full Access is not a storage failure: stay in Read-Only with storage healthy, say who has it, and write no error report.
      if (error instanceof SessionLeaseLostError) {
        await downgradeLauncherSession().catch(() => undefined);
        trackerWindow().__trackerAccessMode = 'read-only';
        setAccessMode('read-only');
        lastActivity.current = Date.now();
        setSessionState('active');
        setSessionMessage('');
        updateHealth(systemId, {
          status: 'healthy',
          message: 'Read-Only Access is active. You can look up status; changes are off.'
        });
        notify(
          `${error.message} Read-Only Access remains active; choose Switch to Full Access again after they log off.`,
          'info',
          'Full Access Is in Use'
        );
        return;
      }
      const reported = await reportOperationalError('Switch to Full Access failed.', error, systemId, {audit: false});
      await activateReadOnlyRecovery(
        systemId,
        'Switch to Full Access failed.',
        error,
        `Read-Only Access remains active. ${reported.message}`,
        reported.detail
      );
    }
  }
  async function openOrganizationStatusFile(file: File) {
    try {
      const text = await file.text(),
        requiresPassphrase = organizationStatusPackageRequiresPassphrase(text);
      // The passphrase is asked before the session opens, so Cancel leaves the access choice as it was.
      const parsed = requiresPassphrase
        ? await new Promise<Awaited<ReturnType<typeof parseOrganizationStatusPackage>> | null>(resolve =>
            setPassphraseRequest({text, resolve})
          )
        : await parseOrganizationStatusPackage(text, '');
      if (!parsed) return;
      await openLauncherSession('read-only');
      const payload = parsed.payload,
        {systemId: offlineSystemId, system: offlineSystem, users: offlineUsers} = offlineSnapshotRecords(payload);
      mappingRestoreStarted.current = true;
      systemRoots().clear();
      trackerWindow().__trackerAccessMode = 'read-only';
      trackerWindow().__activeSystemId = offlineSystemId;
      lastActivity.current = Date.now();
      setAccessMode('read-only');
      setSystems([offlineSystem]);
      setUsers(offlineUsers);
      setRecognitionAliases([]);
      setSelected(offlineSystemId);
      setFolderNames({
        [offlineSystemId]: `Organization Status File · ${new Date(payload.generatedAtUtc).toLocaleString()}`
      });
      setStorageHealth({
        [offlineSystemId]: {status: 'healthy', message: organizationStatusTrustNote(requiresPassphrase)}
      });
      setSessionState('active');
      setSessionMessage('');
    } catch (error) {
      await showOperationalError(
        'Organization Status File could not be opened.',
        error,
        trackerWindow().__activeSystemId,
        {audit: false, fallback: 'The file is invalid or its integrity check failed.'}
      );
    }
  }
  function updateHealth(systemId: string, update: Partial<StorageHealth>) {
    setStorageHealth(current => ({
      ...current,
      [systemId]: {...(current[systemId] ?? {status: 'unmapped'}), ...update}
    }));
  }
  function offerReadOnlyRecovery(context: string, error: unknown, systemId: string) {
    const recovery = readOnlyRecoveryFor(systemId, context, error),
      root = rootFor(systemId);
    setReadOnlyRecovery(root && isPortableRoot(root) ? recovery : {...recovery, backupRestoreAvailable: false});
  }
  async function activateReadOnlyRecovery(
    systemId: string,
    context: string,
    error: unknown,
    message: string,
    healthMessage: string
  ) {
    await downgradeLauncherSession().catch(() => undefined);
    trackerWindow().__trackerAccessMode = 'read-only';
    setAccessMode('read-only');
    lastActivity.current = Date.now();
    setSessionState('active');
    setSessionMessage(message);
    updateHealth(systemId, {status: 'error', message: healthMessage});
    offerReadOnlyRecovery(context, error, systemId);
  }
  async function offerLegacyWorkspaceRecovery(
    error: unknown,
    root: StorageRoot,
    logicalSystemId: string,
    context: string
  ) {
    if (!isPortableRoot(root) || !isLegacyWorkspaceRecoveryRequired(error)) return false;
    try {
      const status = await readLegacyWorkspaceRecovery(root.systemId, logicalSystemId);
      if (!status.required) return false;
      setLegacyRecovery({storageId: root.systemId, logicalSystemId, status});
      lastActivity.current = Date.now();
      setSessionState('active');
      setSessionMessage('Full Access is paused until the older local copy on this computer is recovered.');
      updateHealth(logicalSystemId, {
        status: 'error',
        message: 'An older local copy on this computer must be recovered before you can edit.'
      });
      await reportOperationalError(context, error, logicalSystemId, {audit: false});
      return true;
    } catch {
      return false;
    }
  }
  async function completeLegacyWorkspaceRecovery(result: LegacyWorkspaceRecoveryResult) {
    const systemId = legacyRecovery?.logicalSystemId;
    if (!systemId) return;
    if (result.manifest) await applyVerifiedSystemManifest(systemId, result.manifest);
    recordVerificationRecovery(systemId, result);
    setLegacyRecovery(null);
    lastActivity.current = Date.now();
    setSessionState('active');
    setSessionMessage(
      `Recovery complete. The older local copy and its review ZIP are kept on this computer. Full Access now uses the latest records in the system folder.`
    );
    updateHealth(systemId, {
      status: 'healthy',
      lastSaved: result.saved,
      lastBackup: result.backup,
      message: 'Recovery complete. The new local copy passed its integrity checks.'
    });
  }
  async function continueReadOnlyAfterLegacyRecovery() {
    const context = legacyRecovery;
    if (!context) return;
    const root = rootFor(context.logicalSystemId);
    if (root) {
      try {
        const shared = await readManifestAfterStorageSettles(root);
        if (shared) await applyVerifiedSystemManifest(context.logicalSystemId, shared);
      } catch {}
      await releaseLease(root, sessionId).catch(() => undefined);
    }
    await downgradeLauncherSession();
    trackerWindow().__trackerAccessMode = 'read-only';
    setAccessMode('read-only');
    setLegacyRecovery(null);
    lastActivity.current = Date.now();
    setSessionState('active');
    setSessionMessage(
      'The older local copy is kept on this computer. Read-Only Access is active; nothing in the system folder changed.'
    );
  }
  function recordVerificationRecovery(systemId: string, result: StorageVerificationResult) {
    if (result.backupRecoveryWarning)
      void reportOperationalError(
        'Storage check recovered from a damaged or incomplete backup.',
        new Error(result.backupRecoveryWarning),
        systemId,
        {audit: false}
      );
    if (result.workspaceRebased)
      void appendAudit(
        'CROSS-COMPUTER WORKSPACE RECONCILIATION: non-conflicting local changes were rebased onto the latest verified shared master before Full Access opened',
        systemId
      );
  }
  async function applyVerifiedSystemManifest(systemId: string, value: unknown) {
    const normalized = decodeTrackerManifest(value);
    if (!normalized || normalized.systems.length !== 1 || normalized.systems[0]?.id !== systemId)
      throw new Error(
        'The records in the system folder failed their integrity check or belong to another information system.'
      );
    const clean = stripDemoData(normalized),
      stored = clean.systems[0];
    // stripDemoData removes a system only when both its id and name match one of the old built-in demo
    // systems (for example id 'atlas' with name 'Atlas Operations Network'), so a real system is never
    // removed by name alone. If a genuine demo system is opened, stop here rather than add undefined.
    if (stored === undefined)
      throw new Error(
        'This information system is one of the old built-in demo systems, so it was removed as demo data and cannot be opened.'
      );
    const systemUsers = clean.users.filter(user => user.systemId === systemId),
      systemAliases = clean.recognitionAliases.filter(alias => alias.systemId === systemId),
      stateHash = await sha256Hex(
        JSON.stringify({systems: [stored], users: systemUsers, recognitionAliases: systemAliases})
      );
    if (committedStateHashes.current.get(systemId) !== stateHash) saveGenerations.advance(systemId);
    committedStateHashes.current.set(systemId, stateHash);
    setSystems(current => [...current.filter(item => item.id !== systemId), stored]);
    setUsers(current => [...current.filter(user => user.systemId !== systemId), ...systemUsers]);
    setRecognitionAliases(current => [...current.filter(alias => alias.systemId !== systemId), ...systemAliases]);
    setSelected(systemId);
    return {system: stored, users: systemUsers};
  }
  const systemCommitState = useCallback(
    (nextSystems: SystemRecord[], nextUsers: UserRecord[], systemId: string, nextAliases = recognitionAliases) =>
      systemPayloadCache.getState(
        nextSystems,
        nextUsers,
        systemId,
        {hashState: sha256Hex, buildCsv: csvRows},
        nextAliases
      ),
    [systemPayloadCache, recognitionAliases]
  );
  function systemCommitPayload(
    nextSystems: SystemRecord[],
    nextUsers: UserRecord[],
    systemId: string,
    nextAliases = recognitionAliases
  ) {
    return systemPayloadCache.get(
      nextSystems,
      nextUsers,
      systemId,
      {hashState: sha256Hex, buildCsv: csvRows},
      nextAliases
    );
  }
  useEffect(() => {
    // Read-Only Access has no local changes to report, and the launcher refuses workspace-status without Full Access.
    const root = rootFor(effectiveSelected);
    if (!hydrated || !effectiveSelected || !root || sessionState !== 'active' || !accessModeCanWrite(accessMode)) {
      queueMicrotask(() => setSessionChangeSummary({state: 'unavailable'}));
      return;
    }
    const controller = new AbortController(),
      timer = window.setTimeout(
        () =>
          void (async () => {
            try {
              setSessionChangeSummary({state: 'checking'});
              // Serializing the whole system can take tens of milliseconds, so it waits for an idle moment.
              if (!(await waitForIdle(controller.signal))) return;
              const {stateHash} = await systemCommitState(systems, users, effectiveSelected);
              if (isPortableRoot(root)) {
                const response = await portableRequest(root, 'workspace-status', {
                    method: 'POST',
                    headers: {'Content-Type': 'application/json'},
                    body: JSON.stringify({stateHash}),
                    signal: controller.signal
                  }),
                  status = await decodeJsonResponse(
                    response,
                    'Workspace status',
                    decodeWorkspaceStatusResponse,
                    64 * 1024
                  );
                // The launcher stores its own state hash format, which never equals this page's, so the database is judged by whether this page's state is saved locally and whether the launcher has local saves not yet published.
                const databaseChangePending =
                    status.dirty === undefined || status.metadataCurrent === undefined
                      ? status.databaseChangePending
                      : committedStateHashes.current.get(effectiveSelected) !== stateHash ||
                        status.dirty ||
                        !status.metadataCurrent,
                  recordsClean = !databaseChangePending && !status.evidenceWorkPending && !status.pendingFileCount,
                  clean = recordsClean && !status.moveAuditPending;
                setSessionChangeSummary({
                  state: clean ? 'clean' : status.interruptedRecovery ? 'attention' : 'pending',
                  databaseChangePending,
                  pendingEvidenceCount: status.pendingEvidenceCount,
                  pendingFileCount: status.pendingFileCount,
                  pendingSaarCopyCount: status.pendingSaarCopyCount,
                  interruptedRecovery: status.interruptedRecovery,
                  lastCommittedAt: status.saved,
                  message: status.interruptedRecovery
                    ? 'An interrupted Commit or file transaction is kept for recovery.'
                    : recordsClean && !clean
                      ? 'Audit lines of earlier file moves wait for the next Commit.'
                      : undefined
                });
                return;
              }
              const clean = committedStateHashes.current.get(effectiveSelected) === stateHash;
              setSessionChangeSummary({
                state: clean ? 'clean' : 'pending',
                databaseChangePending: !clean,
                pendingEvidenceCount: 0,
                lastCommittedAt: storageHealth[effectiveSelected]?.lastSaved
              });
            } catch (error) {
              if (!controller.signal.aborted)
                setSessionChangeSummary({
                  state: 'unavailable',
                  message: errorDetail(error, 'Uncommitted changes could not be checked.')
                });
            }
          })(),
        450
      );
    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [
    hydrated,
    effectiveSelected,
    systems,
    users,
    recognitionAliases,
    sessionState,
    accessMode,
    storageHealth,
    systemCommitState
  ]);
  useEffect(() => {
    trackerWindow().__activeSystemId = effectiveSelected;
  }, [effectiveSelected]);
  // Typing in the search box stays responsive: the list re-filters once React has time.
  const directoryQuery = useDeferredValue(query);
  const visible = useMemo(() => {
    const asOf = new Date();
    return (
      users
        .filter(u => u.systemId === effectiveSelected && !systemsById.get(u.systemId)?.archived)
        .filter(u => matchesAccountFilter(u, accountFilter))
        .filter(
          u =>
            emailFilter === 'All email statuses' ||
            (emailFilter === 'Official Email missing' ? !validEmail(u.email.trim()) : validEmail(u.email.trim()))
        )
        .filter(u => orgFilter === 'All organizations' || u.organization === orgFilter)
        .filter(
          u =>
            affiliationFilter === 'All affiliated organizations' ||
            u.affiliatedOrganizations.some(
              value => value.localeCompare(affiliationFilter, undefined, {sensitivity: 'accent'}) === 0
            )
        )
        .filter(u => roleFilter === 'All roles' || u.roles.includes(roleFilter))
        .filter(
          u =>
            privTypeFilter === 'All privileged user types' ||
            u.privilegedTypes.some(type => privilegedTypeMatches(type, privTypeFilter))
        )
        // Cheap filters first; the status filters below read each remaining user's evidence.
        .filter(u => userMatchesDirectoryQuery(u, directoryQuery))
        .filter(u => matchesSaarFilter(u, saarFilter, asOf))
        .filter(u => matchesComplianceFilter(u, complianceFilter, asOf))
        .filter(u => matchesDocumentStatusFilter(u, statusFilter, artifactFilter, asOf))
    );
  }, [
    users,
    systemsById,
    effectiveSelected,
    accountFilter,
    emailFilter,
    saarFilter,
    orgFilter,
    affiliationFilter,
    roleFilter,
    privTypeFilter,
    directoryQuery,
    statusFilter,
    artifactFilter,
    complianceFilter
  ]);
  const shownColumns = useMemo(() => {
    const selectedColumns = directoryColumns.filter(([, kind]) => visibleColumnKinds.includes(kind));
    return visible.length
      ? selectedColumns.filter(([, kind]) => visible.some(u => requirementAppliesToUser(u, kind)))
      : selectedColumns;
  }, [visible, visibleColumnKinds]);
  // Stable, so memoized directory rows do not re-render just because the page did.
  const openDirectoryUser = useCallback((u: UserRecord) => {
    setActiveUser(u);
    setModal('user');
  }, []);
  // A document column that is no longer shown stops sorting the list, so the order always matches a heading.
  const effectiveDirectorySort =
    ['user', 'compliance', 'organization'].includes(directorySort.column) ||
    shownColumns.some(([, kind]) => kind === directorySort.column)
      ? directorySort
      : defaultDirectorySort;
  // Only the screen is sorted; the CSV export keeps reading the filtered list as before.
  const sortedVisible = useMemo(
    () => sortDirectoryUsers(visible, effectiveDirectorySort, new Date()),
    [visible, effectiveDirectorySort]
  );
  // Who each In Progress user's open SAAR request waits on, for the SAAR cell.
  const saarWaitingOnByUser = useMemo(() => inProgressSaarWaitingOn(system?.saarRequests ?? []), [system]);
  const directoryPage = useMemo(
    () => paginateItems(sortedVisible, directoryPageIndex, directoryPageSize(directoryRowsPerPage)),
    [sortedVisible, directoryPageIndex, directoryRowsPerPage]
  );
  function sortDirectory(column: string) {
    setDirectorySort(current => nextDirectorySort(current, column));
    setDirectoryPageIndex(0);
  }
  // The User Directory's empty line; the top pager reads it out when nothing is listed. It is decided from the
  // users the default filters would list (active users outside archived systems), so a system whose users are
  // all disabled never blames filters that are already at their defaults.
  const directoryFiltersSet =
      accountFilter !== defaultAccountFilter ||
      emailFilter !== 'All email statuses' ||
      saarFilter !== 'All SAAR statuses' ||
      orgFilter !== 'All organizations' ||
      affiliationFilter !== 'All affiliated organizations' ||
      roleFilter !== 'All roles' ||
      privTypeFilter !== 'All privileged user types' ||
      statusFilter !== 'All statuses' ||
      artifactFilter !== 'All artifacts' ||
      complianceFilter !== complianceFilterAll ||
      query.trim() !== '',
    directoryListedUsers = systemUsers.filter(u => !systemsById.get(u.systemId)?.archived),
    hasListableUsers = directoryListedUsers.some(u => !u.disabled),
    onlyDisabledUsers = !hasListableUsers && directoryListedUsers.length > 0;
  const directoryEmptyMessage = !system
    ? 'Set up the system (User Administration → Set Up System) or map its folder to begin.'
    : hasListableUsers || directoryFiltersSet
      ? 'No users match these filters.'
      : onlyDisabledUsers
        ? 'All users in this system are disabled.'
        : 'No users yet.';
  // Tiles summarize the whole selected system so directory filters never change them.
  // dashboardStats leaves In Progress users out of every compliance figure and counts them on their own tile.
  const stats = useMemo(
    () => dashboardStats(systemUsers.filter(u => !u.disabled && !systemsById.get(u.systemId)?.archived)),
    [systemUsers, systemsById]
  );
  // The trend chart follows the User Directory filters; disabled and In Progress users are never counted.
  const trendUsers = useMemo(() => visible.filter(u => !u.disabled && !isInProgressUser(u)), [visible]);
  // Manifest v10: while this session may save automatically (Full Access, active, not mid-Sync), record each active
  // user's compliance changes in the selected system. Nothing is written when no state changed.
  useEffect(() => {
    if (!automaticSaveAllowed(hydrated, sessionState, syncRunning, accessMode) || !system || system.archived) return;
    queueMicrotask(() =>
      setUsers(current => {
        const next = recordComplianceHistory(current, new Set([effectiveSelected]));
        return next === current ? current : [...next];
      })
    );
  }, [users, hydrated, sessionState, syncRunning, accessMode, system, effectiveSelected]);
  async function writeSystemManifest(
    h: StorageRoot,
    systemId: string,
    nextSystems = systems,
    nextUsers = users,
    signal?: AbortSignal,
    nextAliases = recognitionAliases
  ) {
    updateHealth(systemId, {
      status: 'saving',
      message: isPortableRoot(h) ? 'Saving changes to the local copy…' : 'Saving records and backup…'
    });
    try {
      const result = await trackedBackupWrite(
        async operationSignal => {
          throwIfSyncCancelled(operationSignal);
          await requireActiveLease(h);
          // The state hash is checked before the database and CSV are built, so an unchanged save builds neither.
          const {stateHash: currentHash} = await systemCommitState(nextSystems, nextUsers, systemId, nextAliases),
            knownHash = committedStateHashes.current.get(systemId),
            previousSaved = storageHealth[systemId]?.lastSaved ?? new Date().toISOString(),
            previousBackup = storageHealth[systemId]?.lastBackup ?? previousSaved;
          if (knownHash === currentHash) return {saved: previousSaved, backup: previousBackup, unchanged: true};
          const {stateHash, database, csv} = await systemCommitPayload(nextSystems, nextUsers, systemId, nextAliases);
          if (isPortableRoot(h)) {
            const commitResponse = await portableRequest(h, 'state-commit', {
                method: 'POST',
                headers: {'Content-Type': 'application/json'},
                body: JSON.stringify({database, csv}),
                signal: operationSignal
              }),
              saved = await decodeJsonResponse(commitResponse, 'Records save', decodeStateCommitResponse),
              unchanged = !!saved.unchanged;
            committedStateHashes.current.set(systemId, stateHash);
            return {
              saved: unchanged ? previousSaved : saved.saved,
              backup: unchanged ? previousBackup : (saved.backup ?? saved.saved),
              unchanged
            };
          }
          throwIfSyncCancelled(operationSignal);
          const operational = await browserOperationalDirectory(h),
            manifestText = JSON.stringify(database, null, 2),
            f = await operational.getFileHandle(manifestFilename, {create: true}),
            w = await f.createWritable();
          try {
            await w.write(manifestText);
            throwIfSyncCancelled(operationSignal);
            await w.close();
          } catch (error) {
            await w.abort().catch(() => undefined);
            throw error;
          }
          const manifestSha256 = await sha256Hex(manifestText);
          await writeTextFile(operational, manifestChecksumFilename, `${manifestSha256}  ${manifestFilename}\n`);
          const backup = await browserSupportDirectory(h, 'backup'),
            today = new Date().toISOString().slice(0, 10),
            bf = await backup.getFileHandle(`user-tracker-${today}.csv`, {create: true}),
            bw = await bf.createWritable();
          try {
            await bw.write(csv);
            throwIfSyncCancelled(operationSignal);
            await bw.close();
          } catch (error) {
            await bw.abort().catch(() => undefined);
            throw error;
          }
          await writeVersionedBackup(backup, database);
          committedStateHashes.current.set(systemId, stateHash);
          return {saved: database.updated, backup: database.updated, unchanged: false};
        },
        signal,
        isPortableRoot(h) ? portableNetworkWriteTimeoutMs : 120000
      );
      if (!result.unchanged) saveGenerations.advance(systemId);
      updateHealth(systemId, {
        status: 'healthy',
        lastSaved: result.saved,
        lastBackup: result.backup,
        message: isPortableRoot(h)
          ? result.unchanged
            ? 'No new changes to save. Changes already saved on this computer reach the system folder at Commit Session or Log Off.'
            : 'Changes are saved on this computer. They reach the system folder at Commit Session or Log Off.'
          : result.unchanged
            ? 'No changes. The records in the system folder and the backup are current.'
            : 'Records and backup are saved.'
      });
      return result;
    } catch (error) {
      updateHealth(systemId, {
        status: 'error',
        message: error instanceof Error ? error.message : 'The records or backup could not be saved.'
      });
      throw error;
    }
  }
  async function saveRecognitionAliases(nextAliases: RecognitionAlias[], action: string, nextUsers = users) {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (!root) throw new Error('Map the selected information system folder first.');
    setRecognitionAliases(nextAliases);
    if (nextUsers !== users) setUsers(nextUsers);
    await writeSystemManifest(root, systemId, systems, nextUsers, undefined, nextAliases);
    warnAuditFailure(await appendAudit(action, systemId));
  }
  configureRecognitionAliasBridge({
    aliases: recognitionAliases,
    users,
    operator: currentActor(),
    save: saveRecognitionAliases
  });
  async function monitorWorkspacePublication(
    h: PortableRoot,
    signal: AbortSignal,
    onPhase: (phase: string, detail?: string, processed?: number, total?: number, unit?: string) => void
  ) {
    while (!signal.aborted) {
      try {
        const response = await portableRequest(h, 'workspace-progress', {signal}),
          progress = await decodeJsonResponse(
            response,
            'Workspace publication progress',
            decodeWorkspacePublicationProgress,
            64 * 1024
          );
        if (progress.active) {
          const detail = progress.filename
            ? `Latest file: ${progress.filename}`
            : progress.total
              ? `${progress.total} evidence file${progress.total === 1 ? '' : 's'} planned.`
              : 'Committing record changes.';
          onPhase(publicationPhaseLabel(progress.phase), detail, progress.processed, progress.total, 'files');
        }
      } catch (error) {
        if (signal.aborted) return;
        console.debug('Commit progress update was temporarily unavailable.', error);
      }
      try {
        await publicationPollDelay(signal);
      } catch {
        return;
      }
    }
  }
  // The file moves that record changes queued for this system are run (with the launcher they are only recorded in the
  // local copy) and the records that gives are saved (commit-preparation.ts). Every publish does it first, so no path
  // publishes the queue undrained. So does a Full Rescan with the launcher, before its run is open: it lists only
  // recorded moves.
  const recordQueuedMoves = (
    h: StorageRoot,
    systemId: string,
    nextSystems: SystemRecord[],
    nextUsers: UserRecord[],
    onProgress?: (done: number, total: number, label: string) => void,
    onSaved?: () => void,
    fullRescan = false
  ) =>
    drainQueuedEvidenceMoves({
      systemId,
      systems: nextSystems,
      users: nextUsers,
      operations: () => queuedMoveOperations(h, queuedMoveStorage, currentActor(), onProgress),
      save: async (saved, savedUsers) => {
        await writeSystemManifest(h, systemId, saved, savedUsers);
        onSaved?.();
        setSystems(saved);
        setUsers(savedUsers);
      },
      audit: async lines => warnAuditFailure(await appendAudits(lines, systemId)),
      fullRescan
    });
  async function publishSystemWorkspace(
    h: StorageRoot,
    systemId: string,
    nextSystems = systems,
    nextUsers = users,
    signal?: AbortSignal,
    onPhase?: (phase: string, detail?: string, processed?: number, total?: number, unit?: string) => void,
    background?: BackgroundCommitRequest
  ): Promise<PreparedPublishResponse> {
    const queued = await recordQueuedMoves(h, systemId, nextSystems, nextUsers, (done, total, label) =>
      onPhase?.(queuedMovesPhase, label, done, total, 'requests')
    );
    return withMoveWarnings(
      await publishRecords(h, systemId, queued.systems, queued.users, signal, onPhase, background),
      queued.warnings
    );
  }
  async function publishRecords(
    h: StorageRoot,
    systemId: string,
    nextSystems: SystemRecord[],
    nextUsers: UserRecord[],
    signal?: AbortSignal,
    onPhase?: (phase: string, detail?: string, processed?: number, total?: number, unit?: string) => void,
    background?: BackgroundCommitRequest
  ): Promise<PublishResponse> {
    if (!isPortableRoot(h)) {
      onPhase?.('Committing to System Folder', 'Saving the records and backup in the system folder.');
      return writeSystemManifest(h, systemId, nextSystems, nextUsers, signal);
    }
    throwIfSyncCancelled(signal);
    onPhase?.('Checking Local Changes', 'Checking for uncommitted changes on this computer.');
    const {stateHash} = await systemCommitState(nextSystems, nextUsers, systemId);
    // A publish of these same records already running is joined; one of other records is waited for first.
    for (let inFlight; (inFlight = publicationBySystem.current.get(systemId)); await inFlight.promise)
      if (inFlight.stateHash === stateHash) return inFlight.promise;
    const promise = (async (): Promise<PublishResponse> => {
      throwIfSyncCancelled(signal);
      updateHealth(systemId, {status: 'saving', message: 'Checking for uncommitted changes in the local copy…'});
      const statusResponse = await portableRequest(h, 'workspace-status', {
          method: 'POST',
          headers: {'Content-Type': 'application/json'},
          body: JSON.stringify({stateHash}),
          signal
        }),
        status = await decodeJsonResponse(statusResponse, 'Workspace status', decodeWorkspaceStatusResponse, 64 * 1024);
      throwIfSyncCancelled(signal);
      if (status.backgroundCommit === true) backgroundCommitOffered.current.add(systemId);
      else backgroundCommitOffered.current.delete(systemId);
      // Skipped only when these exact records were already saved locally, the launcher has no unpublished saves and current metadata, and no evidence work or file move audit line waits. (The launcher's own noChanges compares hashes in different formats, so it is used only by an older launcher.)
      const nothingToPublish =
        status.dirty === undefined || status.metadataCurrent === undefined
          ? status.noChanges
          : committedStateHashes.current.get(systemId) === stateHash &&
            !status.dirty &&
            status.metadataCurrent &&
            !status.evidenceWorkPending &&
            !status.pendingFileCount &&
            !status.moveAuditPending;
      if (nothingToPublish) {
        committedStateHashes.current.set(systemId, stateHash);
        updateHealth(systemId, {
          status: 'healthy',
          lastSaved: status.saved,
          lastBackup: status.backup || status.saved,
          message: 'No record or evidence changes are waiting in the local copy.'
        });
        return {
          saved: status.saved,
          backup: status.backup,
          unchanged: true,
          noChanges: true,
          evidenceFastPath: true,
          stateHash,
          publishedFiles: 0,
          completedFiles: 0,
          completionErrors: [],
          compressedForPublication: 0,
          deferredLocalPdfs: 0,
          reusedFiles: 0,
          archivedConflicts: 0
        };
      }
      onPhase?.(
        'Preparing Evidence',
        status.evidenceWorkPending
          ? `${status.pendingEvidenceCount} indexed evidence file${status.pendingEvidenceCount === 1 ? ' is' : 's are'} pending or recovery work is required.`
          : status.pendingFileCount
            ? `Waiting in the local copy: ${waitingFilesText(status.pendingFileCount, status.pendingSaarCopyCount)}; evidence files are not processed.`
            : 'Only records changed; evidence files are not processed.'
      );
      const {database, csv} = await systemCommitPayload(nextSystems, nextUsers, systemId);
      throwIfSyncCancelled(signal);
      // Background only when the caller asked for it and the launcher offers it (the version gate and Offline Files
      // allow it); only a commit-start refusal the launcher marked falls back to the foreground (startCommit).
      const commit = await startCommit({
        systemId,
        body: JSON.stringify({database, csv}),
        background: status.backgroundCommit === true ? background : undefined,
        request: (stage, body) =>
          portableRequest(h, stage, {method: 'POST', headers: {'Content-Type': 'application/json'}, body, signal}),
        offered: backgroundCommitOffered.current,
        handedOff: commitHandedOff.current,
        foreground: async publish => {
          onPhase?.(
            'Committing to System Folder',
            status.evidenceWorkPending
              ? 'Copying and verifying pending evidence before committing the records.'
              : 'Committing the changed records and backup without scanning evidence.'
          );
          updateHealth(systemId, {
            status: 'saving',
            message: status.evidenceWorkPending
              ? 'Committing pending evidence and record changes to the system folder…'
              : 'Committing record changes to the system folder…'
          });
          const progressController = new AbortController(),
            stopProgress = () => progressController.abort();
          signal?.addEventListener('abort', stopProgress, {once: true});
          const progressMonitor = onPhase
            ? monitorWorkspacePublication(h, progressController.signal, onPhase)
            : Promise.resolve();
          try {
            return await publish();
          } finally {
            progressController.abort();
            signal?.removeEventListener('abort', stopProgress);
            await progressMonitor;
          }
        }
      });
      if (commit.mode === 'background')
        return followBackgroundCommit(h, systemId, commit.jobId, commit.keepSession, signal, onPhase);
      const response = commit.response;
      throwIfSyncCancelled(signal);
      onPhase?.('Verifying Commit', 'Confirming the system folder received the changes.');
      const result = await decodeJsonResponse(
        response,
        'Workspace publication',
        decodePublishResponse,
        100 * 1024 * 1024
      );
      throwIfSyncCancelled(signal);
      if (result.manifest && !result.noChanges) await applyVerifiedSystemManifest(systemId, result.manifest);
      else committedStateHashes.current.set(systemId, stateHash);
      onPhase?.('Finishing Commit', 'Recording the Commit on this computer.');
      const deferredWarning = result.deferredLocalPdfs
          ? ` ${result.deferredLocalPdfs} unfinished local PDF${result.deferredLocalPdfs === 1 ? ' remains' : 's remain'} available for Sync review.`
          : '',
        compressionSummary = result.compressedForPublication
          ? ` ${result.compressedForPublication} associated PDF${result.compressedForPublication === 1 ? ' was' : 's were'} validated and zipped locally before upload.`
          : '';
      const completionWarning = result.completionErrors?.length
        ? ` ${result.completionErrors.length} local warning${result.completionErrors.length === 1 ? ' needs' : 's need'} review. The Commit to the system folder succeeded.`
        : '';
      const message = result.noChanges
        ? 'No changes to commit. Records and evidence files were not changed.'
        : result.evidenceFastPath
          ? result.unchanged && (result.publishedReports ?? 0) + (result.publishedErrorReports ?? 0)
            ? 'Waiting reports were copied to the system folder. No record or evidence changes needed committing.'
            : 'Record changes were committed. No evidence files needed processing.'
          : `Session committed to the system folder. ${result.publishedFiles ?? 0} verified evidence file${result.publishedFiles === 1 ? '' : 's'} copied to the system folder; ${result.completedFiles ?? 0} local cop${result.completedFiles === 1 ? 'y was' : 'ies were'} moved to Complete.${compressionSummary}${result.reusedFiles ? ` ${result.reusedFiles} existing shared ZIP${result.reusedFiles === 1 ? ' was' : 's were'} reused.` : ''}${result.archivedConflicts ? ` ${result.archivedConflicts} routed or conflicting file cop${result.archivedConflicts === 1 ? 'y was' : 'ies were'} preserved with a review filename.` : ''}${completionWarning}${deferredWarning}`;
      updateHealth(systemId, {
        status: 'healthy',
        lastSaved: result.saved,
        lastBackup: result.backup ?? result.saved,
        message
      });
      return result;
    })();
    publicationBySystem.current.set(systemId, {stateHash, promise});
    try {
      return await promise;
    } finally {
      if (publicationBySystem.current.get(systemId)?.promise === promise) publicationBySystem.current.delete(systemId);
    }
  }
  /**
   * Background Commit (BG-3), once the launcher's job took the {database, csv} request and this session's lease
   * (startCommit): follows commit-status, then reloads the local copy from disk, never the copy sent, since the
   * published records can differ. For Commit Session the launcher hands Full Access back to this session when the job
   * completes; Log Off neither reloads nor takes it back, since its window closes.
   */
  async function followBackgroundCommit(
    h: PortableRoot,
    systemId: string,
    jobId: string,
    keepSession: boolean,
    signal?: AbortSignal,
    onPhase?: (phase: string, detail?: string, processed?: number, total?: number, unit?: string) => void
  ): Promise<PublishResponse> {
    const final = await pollCommitJob(
      jobId,
      async () =>
        decodeJsonResponse(
          await portableRequest(h, 'commit-status', {signal}),
          'Background Commit status',
          decodeCommitJobStatus,
          256 * 1024
        ),
      {
        delay: ms => waitForEvidenceReceipt(ms, signal),
        onStatus: status => {
          onPhase?.(commitPanelPhase(status), commitPanelDetail(status), status.processed, status.total, 'files');
          updateHealth(systemId, {status: 'saving', message: commitPanelDetail(status)});
        }
      }
    ).finally(() => commitHandedOff.current.delete(systemId));
    // The outcome first: a completed Commit is reported as completed whatever happens to Full Access afterwards.
    const result = completedCommitResponse(final);
    if (!keepSession) return result;
    // The launcher handed the lease back on completion, so this confirms it. If another operator has Full Access by
    // now, the Commit still stands; this window only loses Full Access.
    const lease = await acquireLease(h, sessionId).catch(() => undefined);
    if (!lease?.acquired) {
      const holder = lease ? leaseHolderMessage(lease) : 'Full Access could not be confirmed.';
      setSessionMessage(
        `The Commit finished, but Full Access passed to another operator. ${holder} Reconnect to continue.`
      );
      setSessionState('blocked');
    }
    const manifest: unknown = await (await portableRequest(h, 'local-manifest', {signal})).json();
    if (manifest) await applyVerifiedSystemManifest(systemId, manifest);
    updateHealth(systemId, {
      status: 'healthy',
      lastSaved: result.saved,
      lastBackup: result.backup ?? result.saved,
      message: 'Session committed to the system folder in the background.'
    });
    return result;
  }
  async function publishForShutdown(root: StorageRoot, systemId: string, background?: BackgroundCommitRequest) {
    const result = await withOperationTimeout(
      signal => publishSystemWorkspace(root, systemId, systems, users, signal, undefined, background),
      {
        timeoutMs: shutdownPublicationTimeoutMs,
        maxTimeoutMs: shutdownPublicationTimeoutMs,
        message: 'The final Commit to the system folder is still running.'
      }
    );
    // Warnings (for example a changed local file left as recorded) are added to the shutdown audit line.
    return {
      performed: result.noChanges !== true,
      result,
      auditSuffix: commitWarningsAuditSuffix(result.moveWarnings ?? [], result.completionErrors),
      warningCount: (result.moveWarnings?.length ?? 0) + (result.completionErrors?.length ?? 0)
    };
  }
  async function releaseLeaseForShutdown(root: StorageRoot) {
    return withOperationTimeout(signal => releaseLease(root, sessionId, signal), {
      timeoutMs: shutdownLeaseReleaseTimeoutMs,
      maxTimeoutMs: shutdownLeaseReleaseTimeoutMs,
      message:
        'Full Access was not released within 15 seconds. It expires on its own shortly, and Full Access can then be opened again.'
    });
  }
  async function disconnectForInactivity(systemId: string, root?: StorageRoot) {
    if (idleDisconnectPending.current) return;
    idleDisconnectPending.current = true;
    try {
      if (trackerWindow().__portableHost) {
        const request = await portableFetch(
          fetch,
          '/api/logoff',
          'idle logoff',
          {method: 'POST', credentials: 'same-origin', cache: 'no-store', keepalive: true, headers: launcherHeaders()},
          false,
          0,
          10000
        );
        if (!request.ok) throw new Error('The Windows launcher did not accept the idle shutdown request.');
      }
      if (root && isPortableRoot(root) && !publicationBySystem.current.has(systemId))
        await waitForPortableStorageIdle(operation =>
          setSessionMessage(
            `The inactivity limit was reached. Waiting for ${operation} to finish before the final verified save and shutdown…`
          )
        );
      if (accessMode === 'read-only') {
        if (root && !(await appendAudit('READ-ONLY SESSION END: inactivity timeout after 15 minutes', systemId)))
          throw new Error('The audit log could not be updated before the idle shutdown.');
      } else if (root) {
        let publication;
        try {
          publication = await publishForShutdown(root, systemId);
        } catch (error) {
          if (!(error instanceof PortableStorageBusyError) || !isPortableRoot(root)) throw error;
          await waitForPortableStorageIdle(
            operation =>
              setSessionMessage(
                `The inactivity limit was reached. Waiting for ${operation} to finish before retrying the final verified save…`
              ),
            30_000
          );
          publication = await publishForShutdown(root, systemId);
        }
        if (
          !(await appendAudit(
            publication.performed
              ? `FULL ACCESS SESSION IDLE: local workspace published and shared backup completed before operator disconnect${publication.auditSuffix}`
              : `FULL ACCESS SESSION IDLE: protected local status confirmed no pending database, evidence, or recovery changes before operator disconnect${publication.auditSuffix}`,
            systemId
          ))
        )
          throw new Error('The audit log could not be updated after the final idle Commit check.');
        await releaseLeaseForShutdown(root);
      }
      if (trackerWindow().__portableHost) {
        setSessionMessage('The inactivity limit was reached. The final save is complete and R.A.P.T.O.R. is closing.');
        setSessionState('logged-off');
        const ready = await portableFetch(
          fetch,
          '/api/shutdown-ready',
          'idle shutdown ready',
          {method: 'POST', credentials: 'same-origin', cache: 'no-store', keepalive: true, headers: launcherHeaders()},
          false,
          0,
          10000
        );
        if (!ready.ok) throw new Error('The Windows launcher could not confirm idle shutdown readiness.');
      } else {
        setSessionMessage(
          `Your ${accessMode === 'read-only' ? 'Read-Only' : 'Full Access'} session was disconnected after 15 minutes without activity.`
        );
        setSessionState('idle');
      }
    } catch (error) {
      if (trackerWindow().__portableHost) {
        void reportOperationalError(
          'Commit at idle disconnect failed. Your changes are kept in the local copy.',
          error,
          systemId
        );
        if (accessMode === 'full') await launcherPost('/api/backup-failed', true);
        await launcherPost('/api/shutdown-ready', true);
        setSessionMessage(
          'The Commit did not finish before the shutdown limit. Your changes are kept in the local copy for recovery the next time R.A.P.T.O.R. starts.'
        );
        setSessionState('logged-off');
      } else {
        const reported = await reportOperationalError('Commit at idle disconnect failed.', error, systemId);
        setSessionMessage(
          `${reported.message}\n\nThe session remains recoverable. Select Try to Reconnect after the active operation finishes.`
        );
        setSessionState('blocked');
      }
    } finally {
      idleDisconnectPending.current = false;
    }
  }
  async function prepareShutdown(reason: string) {
    if (shutdownStarted.current) return;
    shutdownStarted.current = true;
    syncAbort.current?.abort();
    const systemId = trackerWindow().__activeSystemId,
      root = rootFor(systemId);
    if (trackerWindow().__portableHost) await launcherPost('/api/browser-closing', true);
    try {
      if (root && systemId && sessionState === 'active') {
        if (accessMode === 'read-only')
          warnAuditFailure(await appendAudit(`READ-ONLY SESSION END: ${oneLine(reason)}`, systemId));
        else if (commitHandedOff.current.has(systemId)) {
          /* A background Commit already holds the lease and publishes; nothing is left for this window to do. */
        } else if (backgroundCommitOffered.current.has(systemId)) {
          // With background Commit offered, closing the window publishes nothing: the changes stay in the local copy.
          warnAuditFailure(
            await appendAudit(
              `FULL ACCESS APPLICATION SHUTDOWN: no Commit was started; local changes stay in the local copy for the next Commit; reason ${oneLine(reason)}`,
              systemId
            )
          );
          await releaseLeaseForShutdown(root);
        } else {
          const publication = await publishForShutdown(root, systemId);
          warnAuditFailure(
            await appendAudit(
              publication.performed
                ? `FULL ACCESS APPLICATION SHUTDOWN: local workspace published, final backup completed; reason ${oneLine(reason)}${publication.auditSuffix}`
                : `FULL ACCESS APPLICATION SHUTDOWN: protected local status confirmed no pending database, evidence, or recovery changes; reason ${oneLine(reason)}${publication.auditSuffix}`,
              systemId
            )
          );
          await releaseLeaseForShutdown(root);
        }
      }
    } catch (error) {
      void reportOperationalError('Final Commit failed. Your changes are kept in the local copy.', error, systemId);
      if (accessMode === 'full') await launcherPost('/api/backup-failed', true);
    } finally {
      await launcherPost('/api/shutdown-ready', true);
    }
  }
  // prepareShutdown closes over the same current values listed below.
  useEffect(() => {
    const requested = (event: Event) => {
        event.preventDefault();
        void prepareShutdown(shutdownRequestReason(event));
      },
      closing = () => {
        void prepareShutdown('browser window closed');
      };
    window.addEventListener('tracker-shutdown-request', requested);
    window.addEventListener('pagehide', closing);
    return () => {
      window.removeEventListener('tracker-shutdown-request', requested);
      window.removeEventListener('pagehide', closing);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- prepareShutdown is redefined every render; as a dependency it would re-register the listeners on every render
  }, [accessMode, systems, users, recognitionAliases, sessionId, sessionState]);
  /**
   * Maps the system folder. R.A.P.T.O.R. keeps one information system per computer: `replace` opens another system's folder
   * in its place. That asks first and, in Full Access, publishes the current system's pending changes and maps the new folder
   * under a fresh key, so the current system's local workspace is never pointed at another system's folder.
   */
  async function mapFolder(targetSystemId = effectiveSelected, options: {replace?: boolean} = {}) {
    if (accessMode === 'unselected') return;
    if (syncAbort.current) {
      notify('Stop the current Sync before mapping a system folder.', 'warning');
      return;
    }
    const readOnly = accessMode === 'read-only';
    let h: StorageRoot | undefined,
      acquired = false,
      accepted = false,
      unconfirmedChange: [string, string] | undefined,
      mappedSystemId = targetSystemId,
      firstMapNote = '',
      verifiedLastLogon: LastLogonRecord | undefined;
    const leaving = options.replace ? systems.find(s => s.id === targetSystemId) : undefined,
      leavingRoot = leaving ? rootFor(leaving.id) : undefined;
    if (leaving) {
      if (
        !(await requestConfirmation({
          title: 'Open a Different System Folder?',
          summary: `R.A.P.T.O.R. keeps one information system on this computer. Choose the system folder of another system next; it replaces ${leaving.name} here.`,
          items: [
            readOnly || !leavingRoot
              ? `${leaving.name}'s system folder is not changed.`
              : `Pending changes to ${leaving.name} are committed to its system folder first; nothing else in it changes.`,
            `${leaving.name} can be opened again later the same way.`,
            ...(!readOnly && pendingSyncBySystem.current.has(leaving.id)
              ? ['Its open Sync review is discarded. Run Sync again when you open it later.']
              : [])
          ],
          confirmLabel: 'Choose Folder'
        }))
      )
        return;
      if (leavingRoot && !readOnly && sessionState === 'active') {
        try {
          const published = publishWarnings(await publishSystemWorkspace(leavingRoot, leaving.id, systems, users));
          warnAuditFailure(
            await appendAudit(
              `SYSTEM FOLDER CHANGE: pending changes to ${leaving.name} published before choosing another system folder${published.auditSuffix}`,
              leaving.id
            )
          );
          if (
            published.count &&
            !(await requestConfirmation({
              title: 'Commit Finished with Warnings',
              summary: `${leaving.name} was committed.${published.message} Any file move kept for later is made at the next Commit of ${leaving.name}.`,
              confirmLabel: 'Choose Folder'
            }))
          )
            return;
        } catch (error) {
          await showOperationalError(
            'Pending changes to the current system could not be committed before changing folders.',
            error,
            leaving.id
          );
          return;
        }
      }
    }
    try {
      let existing: {systems: SystemRecord[]; users: UserRecord[]; recognitionAliases: RecognitionAlias[]} | null,
        pendingSelection: string | undefined;
      const current = leaving ? undefined : systems.find(s => s.id === targetSystemId);
      // The launcher only inspects the chosen folder; nothing is mapped until the checks below accept it, so a refusal or Cancel changes nothing.
      // Accepted only once the launcher confirms: a choice that expired (10 minutes) or was already used maps nothing, so the session stays as it was.
      const confirmFolder = async () => {
        if (pendingSelection && h && isPortableRoot(h)) {
          const confirmed = await decodeJsonResponse(
            await portableRequest(h, `select-confirm?selection=${encodeURIComponent(pendingSelection)}`, {
              method: 'POST'
            }),
            'Folder selection',
            decodeSelectedFolderResponse
          );
          pendingSelection = undefined;
          replaceNotice(changedLocalCopyNotice(confirmed.otherLocalCopy), 'error', 'Second Local Copy');
          h = {...h, name: confirmed.folderName ?? h.name};
        }
        accepted = true;
        unconfirmedChange = undefined;
      };
      if (trackerWindow().__portableHost) {
        const storageId = leaving ? uid() : targetSystemId || uid(),
          provisional: PortableRoot = {kind: 'portable', systemId: storageId, name: ''},
          response = await portableRequest(provisional, readOnly ? 'select-readonly' : 'select', {method: 'POST'}),
          selection = await decodeJsonResponse(response, 'Folder selection', decodeSelectedFolderResponse);
        if (selection.cancelled) return;
        pendingSelection = selection.selection;
        h = {...provisional, name: selection.folderName ?? 'Mapped system folder'};
        if (selection.manifest) {
          const normalized = decodeTrackerManifest(selection.manifest);
          if (!normalized) throw new Error('The records in the selected folder are damaged.');
          existing = stripDemoData(normalized);
        } else existing = null;
      } else {
        const picker = trackerWindow().showDirectoryPicker;
        if (!picker) {
          notify(
            'Mapping a system folder requires Chrome or Edge; this browser cannot open local folders. No audit entry was written because no system folder is open.',
            'warning',
            'Folder Mapping Unavailable'
          );
          return;
        }
        h = await picker({mode: readOnly ? 'read' : 'readwrite'});
        if (!readOnly) await h.getDirectoryHandle('Template', {create: true});
        existing = readOnly ? await readManifestReadOnly(h) : await readManifest(h);
      }
      let nextSystems = systems,
        nextUsers = users;
      if (existing) {
        const [stored] = existing.systems;
        if (existing.systems.length !== 1 || stored === undefined)
          throw new Error(
            'This folder does not hold the records for exactly one information system. Choose the system folder for one information system.'
          );
        if (current && stored.id !== current.id) {
          // Full Access keeps the current system's local workspace safe by changing systems only through the explicit action; Read-Only writes nothing, so it can switch here.
          if (!readOnly)
            throw new Error(
              `This folder belongs to ${stored.name}, not ${current.name}. To open ${stored.name} instead, use User Administration → Edit System → Use a Different System Folder.`
            );
          if (
            !(await requestConfirmation({
              title: `Open ${stored.name} Instead?`,
              summary: `R.A.P.T.O.R. keeps one information system on this computer. ${stored.name} replaces ${current.name} here; ${current.name}'s system folder is not changed.`,
              confirmLabel: `Open ${stored.name}`
            }))
          )
            return;
        }
        const replaced = leaving ?? (current && stored.id !== current.id ? current : undefined),
          replacedRoot = replaced && replaced.id !== stored.id ? rootFor(replaced.id) : undefined;
        // Recorded in the system being left before the folder is confirmed: in Read-Only, confirming re-points this mapping at the new folder, and the entry would land in the other system's log.
        if (replaced && replacedRoot) {
          warnAuditFailure(
            await appendAudit(
              `SYSTEM FOLDER CHANGE: this computer now opens ${stored.name} instead of ${replaced.name}; ${replaced.name}'s shared folder was not changed`,
              replaced.id
            )
          );
          unconfirmedChange = [
            replaced.id,
            `SYSTEM FOLDER CHANGE NOT COMPLETED: ${stored.name} was not opened; this computer still opens ${replaced.name}`
          ];
        }
        await confirmFolder();
        if (replaced) {
          // Its files carry this mapping's storage id and the system gets a new one, so the review cannot be reopened. Cleared while the lease is held.
          if (!readOnly) await rememberSyncReview(replaced.id, null);
          pendingSyncBySystem.current.delete(replaced.id);
          setPendingSync(null);
        }
        if (replaced && replaced.id !== stored.id) {
          if (replacedRoot) {
            if (!readOnly) await releaseLease(replacedRoot, sessionId).catch(() => undefined);
            systemRoots().delete(replaced.id);
          }
          setFolderNames({});
          setStorageHealth({});
        } else if (leaving && leavingRoot && !readOnly)
          await releaseLease(leavingRoot, sessionId).catch(() => undefined);
        mappedSystemId = stored.id;
        nextSystems = [stored];
        nextUsers = existing.users.filter(u => u.systemId === stored.id);
        setSystems(nextSystems);
        setUsers(nextUsers);
        setRecognitionAliases(existing.recognitionAliases.filter(alias => alias.systemId === stored.id));
        setSelected(stored.id);
      } else {
        if (readOnly) throw new Error('Read-Only Access requires an existing R.A.P.T.O.R. system folder.');
        if (leaving)
          throw new Error(
            'That folder does not contain a R.A.P.T.O.R. system. Choose the system folder of an existing system.'
          );
        if (!current)
          throw new Error(
            'Set up the information system first (User Administration → Set Up System), or select a folder that already contains a system.'
          );
        await confirmFolder();
        mappedSystemId = current.id;
      }
      const mappedLease = readOnly ? {acquired: true} : await acquireLease(h, sessionId),
        // h is not assigned again after confirmFolder above, so its name is final here.
        mappedFolderName = h.name;
      if (!mappedLease.acquired) {
        const holder = leaseHolderMessage(mappedLease),
          error = new SessionLeaseLostError(holder);
        systemRoots().set(mappedSystemId, h);
        trackerWindow().__activeSystemId = mappedSystemId;
        setFolderNames(names => ({...names, [mappedSystemId]: mappedFolderName}));
        presentLastLogon(await readLastLogon(h).catch(() => emptyLastLogonRecord()), mappedSystemId, nextSystems);
        await activateReadOnlyRecovery(
          mappedSystemId,
          'Full Access is in use by another operator.',
          error,
          `${holder} The system is available in Read-Only Access.`,
          `${holder} Read-Only status is available.`
        );
        warnAuditFailure(
          await appendAudit(
            'READ-ONLY SESSION START: mapped system opened without Full Access because another operator owns the exclusive editor lease',
            mappedSystemId
          )
        );
        return {handle: h, systemId: mappedSystemId};
      }
      acquired = !readOnly;
      systemRoots().set(mappedSystemId, h);
      trackerWindow().__activeSystemId = mappedSystemId;
      void flushPendingErrorReports(mappedSystemId);
      setFolderNames(names => ({...names, [mappedSystemId]: mappedFolderName}));
      if (!readOnly) {
        try {
          if (!existing) {
            await writeSystemManifest(h, mappedSystemId, nextSystems, nextUsers);
            firstMapNote = publishWarnings(
              await publishSystemWorkspace(h, mappedSystemId, nextSystems, nextUsers)
            ).message;
          }
          updateHealth(mappedSystemId, {
            status: 'checking',
            message: 'Checking the records, backup and audit log…'
          });
          const verification = await verifyMappedStorageHealth(h, mappedSystemId, true, true);
          verifiedLastLogon = verification.lastLogon;
          recordVerificationRecovery(mappedSystemId, verification);
          updateHealth(mappedSystemId, {
            status: 'healthy',
            lastSaved: verification.saved,
            lastBackup: verification.backup,
            message: `Records, backup ${verification.filename} and ${verification.auditEntries} audit-log entries checked at start-up.${firstMapNote}${verification.checksumInitialized ? ' First check recorded for these older records.' : ''}${verification.backupRecoveryWarning ? ` ${verification.backupRecoveryWarning}` : ''}`
          });
        } catch (error) {
          if (
            await offerLegacyWorkspaceRecovery(
              error,
              h,
              mappedSystemId,
              'Mapped-folder startup storage verification failed.'
            )
          )
            return {handle: h, systemId: mappedSystemId};
          await releaseLease(h, sessionId);
          acquired = false;
          const reported = await reportOperationalError(
            'Mapped-folder startup storage verification failed.',
            error,
            mappedSystemId,
            {audit: false}
          );
          await activateReadOnlyRecovery(
            mappedSystemId,
            'Mapped-folder startup storage verification failed.',
            error,
            `Full Access was not opened because the start-up check failed. Read-Only Access remains available. ${reported.message}`,
            reported.detail
          );
          return {handle: h, systemId: mappedSystemId};
        }
      }
      if (!verifiedLastLogon) verifiedLastLogon = await readLastLogon(h).catch(() => emptyLastLogonRecord());
      presentLastLogon(verifiedLastLogon, mappedSystemId, nextSystems);
      setSessionState('active');
      setSessionMessage('');
      lastActivity.current = Date.now();
      warnAuditFailure(
        await appendAudit(
          `${readOnly ? 'READ-ONLY SESSION START' : 'MAP SYSTEM FOLDER'}: ${nextSystems.find(s => s.id === mappedSystemId)?.name}; loaded ${nextUsers.filter(u => u.systemId === mappedSystemId).length} users${readOnly ? '; no editor lease acquired' : '; startup integrity verified; Sync not started'}`,
          mappedSystemId
        )
      );
      if (readOnly)
        updateHealth(mappedSystemId, {
          status: 'healthy',
          message: 'Read-Only Access is active. You can look up status; changes are off.'
        });
      return {handle: h, systemId: mappedSystemId};
    } catch (error) {
      if (acquired && h) await releaseLease(h, sessionId);
      const reported = !isSyncCancellation(error)
        ? await showOperationalError('System folder mapping failed.', error, mappedSystemId || targetSystemId)
        : undefined;
      if (!accepted) {
        /* refused before anything was mapped: the current session and its health stay as they were */ if (
          unconfirmedChange
        )
          warnAuditFailure(await appendAudit(unconfirmedChange[1], unconfirmedChange[0]));
        return;
      }
      if (mappedSystemId && rootFor(mappedSystemId) === h) systemRoots().delete(mappedSystemId);
      updateHealth(mappedSystemId || targetSystemId, {
        status: 'error',
        message: reported?.detail ?? errorDetail(error, 'Folder mapping failed.')
      });
      setSessionState('unmapped');
      return;
    }
  }
  async function scan(
    dir: StorageRoot,
    onProgress?: (processed: number, total?: number, filename?: string) => void,
    signal?: AbortSignal,
    found: string[] = [],
    depth = 0,
    handles = new Map<string, EvidenceHandle>(),
    rejected: ScanRejection[] = [],
    counter = {value: 0},
    evidence: ScannedEvidence[] = [],
    relativeDirectory = '',
    forceFull = false,
    browserCache?: BrowserScanCacheState,
    includeSaarHistory = false,
    organization?: string,
    legacyImport = false,
    portablePayload?: unknown
  ) {
    throwIfSyncCancelled(signal);
    if (depth === 0) syncDigests.current.clear();
    if (!isPortableRoot(dir) && !forceFull)
      throw new Error(
        'Sync without Full Rescan works only when R.A.P.T.O.R. is opened from its Windows launcher. Select Full Rescan to sync this system folder.'
      );
    if (isPortableRoot(dir)) {
      const query = `scan?rules=${encodeURIComponent(evidenceValidationCacheVersion)}&full=${forceFull ? '1' : '0'}&legacy=${legacyImport ? '1' : '0'}${organization ? `&organization=${encodeURIComponent(organization)}` : ''}`,
        raw = portablePayload ?? (await (await portableRequest(dir, query, {signal})).json()),
        payload = unpackPortableScan<{
          name: string;
          path: string;
          size?: number;
          lastModifiedUnixMs?: number;
          accepted?: boolean;
          error?: string;
          unchanged?: boolean;
          encryptedPdf?: boolean;
          externalSharedAddition?: boolean;
        }>(raw),
        items = payload.items,
        runId = payload.runId;
      throwIfSyncCancelled(signal);
      let unchanged = 0,
        validated = 0,
        ignored = 0;
      onProgress?.(0, items.length);
      // Start the browser content checks in Sync order; the rechecker reads several files at once and the loop below still records results in order.
      const recheck = createEvidenceRechecker(dir.name, signal),
        entries = items.map(item => {
          const cleanName = oneLine(item.name),
            cleanPath = String(item.path)
              .replace(/[\r\n\u0000]/g, '')
              .trim(),
            ref: PortableFileRef = {kind: 'portable', systemId: dir.systemId, path: cleanPath, name: cleanName},
            skip =
              !!item.unchanged &&
              !item.encryptedPdf &&
              !signatureCheckDue(recordedEvidence, dir.systemId, cleanName, cleanPath) &&
              !contentRecheckDue(recordedPdfs, dir.systemId, cleanName),
            check =
              !insideArchiveTree(cleanPath) &&
              !insidePermanentSaarArchive(cleanPath) &&
              acceptsEvidenceExtension(cleanName) &&
              !!cleanPath &&
              cleanPath.length <= 32767 &&
              item.accepted !== false &&
              !skip
                ? recheck(
                    operationSignal => portableFile(ref, operationSignal),
                    cleanName,
                    cleanPath,
                    !isRecordedEvidence(recordedEvidence, dir.systemId, cleanName, cleanPath),
                    filenameMatchesKind(withoutReworkMarker(cleanName), 'SAAR') ||
                      isHeldSaarTemplateName(dir.systemId, cleanName)
                  )
                : undefined;
          check?.catch(() => undefined);
          return {item, cleanName, cleanPath, ref, skip, check};
        });
      for (const {item, cleanName, cleanPath, ref, skip, check} of entries) {
        throwIfSyncCancelled(signal);
        const supportedEvidence = acceptsEvidenceExtension(cleanName),
          historicalSaar = insidePermanentSaarArchive(cleanPath) && filenameMatchesKind(cleanName, 'SAAR');
        counter.value++;
        try {
          if (insideArchiveTree(cleanPath) || insidePermanentSaarArchive(cleanPath)) continue;
          if (!supportedEvidence) {
            ignored++;
            continue;
          }
          if (skip) unchanged++;
          else validated++;
          if (!cleanPath || cleanPath.length > 32767) {
            rejected.push({filename: cleanName, reason: unusablePathReason(cleanPath, item.error)});
            continue;
          }
          if (item.accepted === false || !acceptsEvidenceExtension(cleanName)) {
            rejected.push({
              filename: cleanName,
              reason: oneLine(item.error ?? 'Only PDF evidence or a ZIP containing one PDF is accepted.'),
              path: cleanPath,
              ref,
              unchanged: !!item.unchanged
            });
            continue;
          }
          if (skip || historicalSaar) {
            found.push(cleanName);
            evidence.push({
              id: cleanPath,
              path: cleanPath,
              filename: withoutReworkMarker(cleanName),
              ref,
              size: item.size,
              lastModifiedUnixMs: item.lastModifiedUnixMs,
              unchanged: !!item.unchanged,
              encryptedPdf: !!item.encryptedPdf,
              externalSharedAddition: !!item.externalSharedAddition
            });
            if (!handles.has(cleanName)) handles.set(cleanName, ref);
            continue;
          }
          try {
            if (!check) throw new Error('The evidence file was not checked.');
            const result = await check;
            throwIfSyncCancelled(signal);
            syncDigests.current.record(cleanPath, {
              size: item.size ?? result.file.size,
              lastModifiedUnixMs: item.lastModifiedUnixMs ?? result.file.lastModified,
              containerSha256: result.containerSha256,
              pdfSha256: result.pdfSha256,
              encryptedPdf: result.encryptedPdf,
              pdfName: result.pdfName,
              saarFields: result.saarFields
            });
            found.push(cleanName);
            evidence.push({
              id: cleanPath,
              path: cleanPath,
              filename: withoutReworkMarker(cleanName),
              ref,
              size: item.size ?? result.file.size,
              lastModifiedUnixMs: item.lastModifiedUnixMs ?? result.file.lastModified,
              unchanged: false,
              encryptedPdf: result.encryptedPdf,
              externalSharedAddition: !!item.externalSharedAddition
            });
            if (!handles.has(cleanName)) handles.set(cleanName, ref);
          } catch (error) {
            throwIfSyncCancelled(signal);
            rejected.push({
              filename: cleanName,
              reason: error instanceof Error ? error.message : 'The evidence file is unreadable.',
              path: cleanPath,
              ref
            });
          }
        } finally {
          onProgress?.(counter.value, items.length, cleanName);
        }
      }
      return {files: found, handles, rejected, scanned: counter.value, evidence, unchanged, validated, ignored, runId};
    }
    const ownsCache = !browserCache;
    if (!browserCache)
      browserCache = {
        previous: await readBrowserSyncIndex(dir, forceFull),
        next: [],
        unchanged: 0,
        validated: 0,
        ignored: 0
      };
    if (depth > 25) throw new Error('Folder nesting limit exceeded');
    const historicalSaarDirectory = insidePermanentSaarArchive(relativeDirectory);
    const dailyIncomingOnly = !legacyImport && !forceFull;
    // The cast stays: entries() is declared in lib dom.asynciterable, which tsconfig's lib list does not include.
    for await (const [name, entry] of (dir as DirectoryWithEntries).entries()) {
      throwIfSyncCancelled(signal);
      if (counter.value >= 100000) throw new Error('File scan limit exceeded');
      if (entry.kind === 'directory') {
        const value = name.trim().toLowerCase(),
          reworkDirectory = value === 'rework' || value.endsWith(' rework'),
          incomingDirectory = organizationIncomingDirectory(name),
          artifactDirectory = organizationArtifactDirectory(name);
        if (
          reworkDirectory ||
          permanentSaarArchiveDirectory(name) ||
          historicalSaarDirectory ||
          (dailyIncomingOnly && artifactDirectory && !incomingDirectory) ||
          (managedEvidenceDirectory(name) && (!permanentSaarArchiveDirectory(name) || !includeSaarHistory))
        )
          continue;
      }
      if (isFileHandle(entry)) {
        if (historicalSaarDirectory && (!acceptsEvidenceExtension(name) || !filenameMatchesKind(name, 'SAAR')))
          continue;
        if (browserRootControlFilename(name)) continue;
        const cleanName = oneLine(entry.name),
          path = relativeDirectory ? `${relativeDirectory}/${cleanName}` : cleanName;
        if (dailyIncomingOnly && !insideOrganizationIncoming(path) && !insideOrganizationRework(path)) continue;
        counter.value++;
        const supportedEvidence = acceptsEvidenceExtension(cleanName),
          ref: BrowserFileRef = {
            kind: 'browser',
            path,
            name: cleanName,
            parent: dir,
            handle: entry
          };
        try {
          const file = await ref.handle.getFile(),
            current: SyncIndexEntry = {
              path,
              name: cleanName,
              size: file.size,
              lastModifiedUnixMs: file.lastModified,
              accepted: false,
              error: '',
              encryptedPdf: false
            },
            previous = browserCache.previous.get(syncIndexKey(path)),
            reworkEvidence = insideOrganizationRework(path),
            cached =
              !(legacyImport && reworkEvidence) &&
              !!previous &&
              syncIndexEntryMatches(previous, current) &&
              !contentRecheckDue(recordedPdfs, effectiveSelected, cleanName);
          let checkedDigest: FileDigest | undefined;
          if (!supportedEvidence) {
            browserCache.ignored++;
            browserCache.next.push({
              ...current,
              accepted: false,
              error: 'Only PDF evidence or a ZIP containing one PDF is accepted.'
            });
            continue;
          }
          if (cached) {
            browserCache.unchanged++;
            current.accepted = previous.accepted;
            current.error = previous.error;
            current.encryptedPdf = previous.encryptedPdf;
          } else if (historicalSaarDirectory) {
            browserCache.validated++;
            current.accepted = true;
          } else {
            browserCache.validated++;
            let cacheable = true;
            try {
              if (!acceptsEvidenceExtension(cleanName))
                throw new Error('Only PDF evidence or a ZIP containing one PDF is accepted.');
              if (file.size > evidenceFileLimit) throw new Error('The file exceeds the 100 MB evidence limit.');
              const checked = await withReadRetry(
                async operationSignal => {
                  const retryFile = await ref.handle.getFile(),
                    bytes = new Uint8Array(await retryFile.arrayBuffer()),
                    inspected = inspectEvidenceBytes(cleanName, bytes),
                    encryptedPdf = await validateReadableOrStrictEncryptedEvidence(
                      inspected,
                      withoutReworkMarker(cleanName),
                      path,
                      '',
                      undefined,
                      {requireSignature: !isRecordedEvidence(recordedEvidence, effectiveSelected, cleanName, path)}
                    );
                  throwIfSyncCancelled(operationSignal);
                  // Hashing the bytes already read gives this Sync its digest (for "Changed since recorded") with no extra read.
                  const digest = await digestOfCheckedBytes(bytes, inspected, encryptedPdf, {
                    size: retryFile.size,
                    lastModifiedUnixMs: retryFile.lastModified
                  });
                  return {encryptedPdf, digest};
                },
                {
                  timeoutMs: 30000,
                  retryTimeoutMs: 60000,
                  signal,
                  message: `${cleanName} could not be validated within 30 seconds.`,
                  retryMessage: `${cleanName} could not be validated after one retry within 60 seconds.`
                }
              );
              throwIfSyncCancelled(signal);
              current.encryptedPdf = checked.encryptedPdf;
              checkedDigest = checked.digest;
              current.accepted = true;
            } catch (error) {
              throwIfSyncCancelled(signal);
              current.error = error instanceof Error ? oneLine(error.message) : 'The evidence file is unreadable.';
              if (
                error instanceof DOMException &&
                ['NotAllowedError', 'NotReadableError', 'SecurityError'].includes(error.name)
              )
                cacheable = false;
            }
            const after = await ref.handle.getFile();
            if (after.size !== current.size || after.lastModified !== current.lastModifiedUnixMs) {
              current.accepted = false;
              current.error = 'The evidence file changed during Sync. Run Sync again.';
              rejected.push({filename: cleanName, reason: current.error, path, ref});
              continue;
            }
            if (!cacheable) {
              rejected.push({
                filename: cleanName,
                reason: current.error || 'The evidence file could not be read.',
                path,
                ref
              });
              continue;
            }
          }
          browserCache.next.push(current);
          if (!current.accepted) {
            rejected.push({
              filename: cleanName,
              reason: current.error || 'The evidence file is unreadable.',
              path,
              ref,
              unchanged: cached
            });
            continue;
          }
          if (checkedDigest) syncDigests.current.record(path, checkedDigest);
          found.push(cleanName);
          evidence.push({
            id: path,
            path,
            filename: withoutReworkMarker(cleanName),
            ref,
            size: file.size,
            lastModifiedUnixMs: file.lastModified,
            unchanged: cached,
            encryptedPdf: !!current.encryptedPdf
          });
          if (!handles.has(cleanName)) handles.set(cleanName, ref);
        } catch (error) {
          throwIfSyncCancelled(signal);
          if (supportedEvidence)
            rejected.push({
              filename: cleanName,
              reason: error instanceof Error ? error.message : 'The evidence file is unreadable.',
              path,
              ref
            });
          else browserCache.ignored++;
        } finally {
          onProgress?.(counter.value, undefined, cleanName);
        }
      } else if (isDirectoryHandle(entry))
        await scan(
          entry,
          onProgress,
          signal,
          found,
          depth + 1,
          handles,
          rejected,
          counter,
          evidence,
          relativeDirectory ? `${relativeDirectory}/${name}` : name,
          forceFull,
          browserCache,
          includeSaarHistory,
          organization,
          legacyImport
        );
    }
    if (ownsCache)
      try {
        await writeBrowserSyncIndex(dir, browserCache.next);
      } catch (error) {
        void reportOperationalError(
          'Shared Sync index save failed; validated scan results remain usable.',
          error,
          trackerWindow().__activeSystemId,
          {audit: false}
        );
      }
    if (ownsCache && rejected.length)
      void reportOperationalError(
        `Sync scan recorded ${rejected.length} rejected or unreadable file${rejected.length === 1 ? '' : 's'}.`,
        new Error(rejected.map(item => `${item.path}: ${item.reason}`).join('\n')),
        trackerWindow().__activeSystemId,
        {audit: false}
      );
    return {
      files: found,
      handles,
      rejected,
      scanned: counter.value,
      evidence,
      unchanged: browserCache.unchanged,
      validated: browserCache.validated,
      ignored: browserCache.ignored,
      runId: undefined
    };
  }
  function duplicateArchiveCandidates(
    usersToCheck: UserRecord[],
    evidence: ScannedEvidence[],
    updates: SyncCandidate[],
    mappedFolderName = ''
  ) {
    const archiveCandidates: ArchiveCandidate[] = [],
      evidenceByIdentity = new Map<string, ScannedEvidence[]>(),
      updateIds = new Map(
        updates.map(candidate => [
          `${candidate.userId}\0${candidate.kind}\0${candidate.filename.toUpperCase()}`,
          candidate.id
        ])
      );
    for (const item of evidence) {
      const identity = identityFromFilename(item.filename);
      if (!identity) continue;
      const key = identityKey(identity.last, identity.first),
        group = evidenceByIdentity.get(key);
      if (group) group.push(item);
      else evidenceByIdentity.set(key, [item]);
    }
    for (const user of usersToCheck) {
      const identityEvidence = (evidenceByIdentity.get(identityKey(user.last, user.first)) ?? []).filter(
        item =>
          organizationFromFolderPath(item.path, mappedFolderName, {
            last: user.last,
            first: user.first
          }).toUpperCase() === user.organization.toUpperCase()
      );
      for (const kind of requiredKinds(user)) {
        const matches = identityEvidence.filter(
            item => filenameMatchesKind(item.filename, kind) && !!parseDate(item.filename)
          ),
          selection = selectSupersededEvidence(
            matches,
            item => parseDate(item.filename),
            item => {
              const preview = {
                ...user,
                artifacts: [
                  ...user.artifacts.filter(artifact => canonicalArtifactKind(artifact.kind) !== kind),
                  {kind, filename: item.filename}
                ]
              };
              return statusFor(preview, kind) === 'Current';
            },
            item => item.path,
            item => {
              const date = normalizeFilenameDate(item.filename),
                folderOrganization = organizationFromFolderPath(
                  item.path,
                  mappedFolderName || organizationFrom(item.filename) || ''
                ),
                organization = normalizeFilenameOrganization(date?.normalized ?? item.filename, folderOrganization);
              return !date?.changed && !organization?.changed;
            }
          ),
          newest = selection.current;
        if (!newest) continue;
        const storedFilename = newestArtifactFor(user, kind)?.filename ?? '',
          approval = supersedingEvidenceApproval(
            storedFilename,
            newest.filename,
            updateIds.get(`${user.id}\0${kind}\0${newest.filename.toUpperCase()}`)
          );
        if (!approval) continue;
        for (const item of selection.superseded)
          archiveCandidates.push({
            id: `archive:${user.id}:${kind}:${item.id}`,
            userId: user.id,
            kind,
            filename: item.filename,
            path: item.path,
            currentFilename: newest.filename,
            requiresCandidateId: approval.requiresCandidateId,
            ref: item.ref
          });
      }
    }
    return distinctByPath(archiveCandidates);
  }
  async function syncMapped(
    systemId: string,
    h: StorageRoot,
    baseSystems = systems,
    baseUsers = users,
    forceFull = false,
    organization?: string,
    syncMode: SyncMode = 'daily'
  ) {
    if (syncAbort.current) return;
    if (syncInProgress.current || publicationBySystem.current.has(systemId)) {
      notify(syncBusyMessage, 'warning');
      return;
    }
    const controller = new AbortController();
    syncAbort.current = controller;
    syncInProgress.current = true;
    lastActivity.current = Date.now();
    setSyncRunning(true);
    let finishLauncherOperation: (() => void) | undefined,
      ended = syncEndedEarly(false);
    const run = syncRunMoves(applyEvidenceRename, async (lines, id) => warnAuditFailure(await appendAudits(lines, id))),
      stopNote = isPortableRoot(h) ? queuedMovesStopNote : '';
    setSyncText('Scanning…');
    const scopeLabel = organization ? `${organization} Organization` : 'Entire System',
      legacyImport = isLegacyImport(syncMode),
      modeLabel = syncModeLabel(syncMode);
    const syncJob = createSyncJob(isPortableRoot(h) ? h.systemId : systemId, modeLabel, scopeLabel);
    activeSyncJobs.set(systemId, syncJob);
    startProcessing(
      forceFull ? `${scopeLabel} ${modeLabel} Full Rescan` : `${scopeLabel} ${modeLabel}`,
      'Loading User Records',
      undefined,
      'files'
    );
    try {
      finishLauncherOperation = await startLauncherProtectedOperation();
      const uncleared = await rememberSyncReview(systemId, null);
      if (uncleared) throw syncReviewNotCleared(uncleared.error);
      const prior = pendingSyncBySystem.current.get(systemId);
      if (prior) await commitSyncRuns(h, prior.syncRunIds);
      pendingSyncBySystem.current.delete(systemId);
      setPendingSync(null);
      await persistSyncJob(h, syncJob);
      if (forceFull && isPortableRoot(h)) {
        ({systems: baseSystems, users: baseUsers} = await recordQueuedMoves(
          h,
          systemId,
          baseSystems,
          baseUsers,
          (done, total, label) => updateProcessing(queuedMovesPhase, done, total, label, 'requests'),
          () => (ended = syncEndedEarly(true)),
          true
        ));
        const kept = queuedMovesKeptWarning(baseSystems, systemId);
        if (kept) notify(kept, 'warning');
      }
      setFullRescanRun(forceFull);
      const shared = await readManifest(h, controller.signal, true);
      throwIfSyncCancelled(controller.signal);
      const currentSystem = baseSystems.find(s => s.id === systemId),
        sourceSystem = shared?.systems[0] ?? currentSystem;
      if (!sourceSystem) throw new Error('The selected information system could not be loaded.');
      let sourceUsers = (
        shared?.users.filter(u => u.systemId === sourceSystem.id) ??
        baseUsers.filter(u => u.systemId === sourceSystem.id)
      ).map(user => ({...user, artifacts: [...user.artifacts]}));
      if (forceFull) {
        updateProcessing(
          'Recovering Active Associated Evidence',
          0,
          sourceUsers.length,
          organization
            ? `Checking ${organization} Archive folders for evidence still associated with active users.`
            : 'Checking organization Archive folders for evidence still associated with active users.',
          'users'
        );
        const recovery = await restoreActiveArchivedEvidence(h, sourceUsers, controller.signal, organization);
        sourceUsers = recovery.users;
        throwIfSyncCancelled(controller.signal);
        const recoveredMoves = recovery.result.restored.filter(item => !item.alreadyActive);
        if (recoveredMoves.length || recovery.result.errors.length) {
          const actions = [
            ...recoveredMoves.map(
              item =>
                `RESTORE ACTIVE ASSOCIATED EVIDENCE: ${item.source} moved to ${item.path}; user ${item.userId}; artifact ${item.kind}; recorded association retained`
            ),
            ...recovery.result.errors.map(item =>
              errorAuditAction(`Active associated evidence recovery failed for ${item.filename}.`, item.message)
            )
          ];
          warnAuditFailure(await appendAudits(actions, sourceSystem.id));
        }
      }
      updateProcessing(
        'Applying Archive Preflight',
        0,
        undefined,
        organization
          ? `Checking only the ${organization} organization folder.`
          : legacyImport || forceFull
            ? 'Checking the selected folders for files to archive or repair.'
            : 'Checking new files at the top of each organization folder, including REWORK files. Filed evidence is not rechecked.',
        'files'
      );
      let retention: ReworkRetentionResult,
        portablePipelineScan: unknown,
        portablePipelineDiagnostics: Record<string, unknown> | undefined;
      if (isPortableRoot(h)) {
        await requireActiveLease(h);
        const query = `sync-pipeline?rules=${encodeURIComponent(evidenceValidationCacheVersion)}&full=${forceFull ? '1' : '0'}&legacy=${legacyImport ? '1' : '0'}${organization ? `&organization=${encodeURIComponent(organization)}` : ''}`,
          response = await portableRequest(h, query, {method: 'POST', signal: controller.signal}),
          pipeline = await decodeJsonResponse(
            response,
            'Sync pipeline',
            decodeSyncPipelineResponse,
            launcherSerializerByteLimit
          );
        retention = pipeline.retention;
        portablePipelineScan = pipeline.scan;
        portablePipelineDiagnostics = pipeline.diagnostics;
      } else {
        if (!forceFull)
          throw new Error(
            'Sync without Full Rescan works only when R.A.P.T.O.R. is opened from its Windows launcher. Select Full Rescan to sync this system folder.'
          );
        retention = await processReworkRetention(h, controller.signal, forceFull, organization, legacyImport);
      }
      throwIfSyncCancelled(controller.signal);
      const retentionAudits = [
        ...retention.moved.map(
          item =>
            `${item.bucket === 'Unaccepted File Format' ? 'UNACCEPTED FILE FORMAT' : 'ARCHIVE PREFLIGHT'}: ${item.source} moved to ${item.archived}; evidence date ${item.evidenceDate}; destination ${item.bucket}; filename preserved`
        ),
        ...(retention.compressed ?? []).map(
          item =>
            `ARCHIVE COMPRESSION: ${item.source} converted to verified one-PDF ZIP ${item.compressed}; source PDF removed after ZIP verification`
        ),
        ...(retention.preserved ?? [])
          .filter(item => !item.auditRecorded)
          .map(
            item =>
              `PRESERVE OPERATOR-MARKED INCOMPLETE EVIDENCE: ${item.source}; SHA-256 ${item.sha256}; reason ${item.reason}`
          ),
        ...retention.errors.map(item => errorAuditAction(`Archive preflight failed for ${item.path}.`, item.message))
      ];
      if (retentionAudits.length) warnAuditFailure(await appendAudits(retentionAudits, sourceSystem.id));
      updateProcessing(
        'Discovering and Validating Files',
        0,
        undefined,
        'The file total will appear after folder discovery.',
        'files'
      );
      let lastReported = 0;
      const scanProgress = (processed: number, total?: number, filename?: string) => {
        if (processed === 0 || processed === 1 || processed === total || processed - lastReported >= 5) {
          lastReported = processed;
          updateProcessing(
            'Discovering and Validating Files',
            processed,
            total,
            filename ? `Processing: ${oneLine(filename).slice(0, 120)}` : undefined,
            'files'
          );
        }
      };
      sourceUsers = removePreflightArchivedArtifacts(
        sourceUsers,
        retention.moved,
        new Date().toISOString(),
        currentActor()
      );
      const browserScope =
          organization && !isPortableRoot(h) ? await browserOrganizationScope(h, organization) : undefined,
        scanRoot: StorageRoot = browserScope?.directory ?? h,
        scanRelative = browserScope?.path ?? '',
        scanStarted = performance.now();
      let scanResult = await scan(
        scanRoot,
        scanProgress,
        controller.signal,
        [],
        0,
        new Map<string, EvidenceHandle>(),
        [],
        {value: 0},
        [],
        scanRelative,
        forceFull,
        undefined,
        false,
        organization,
        legacyImport,
        portablePipelineScan
      );
      const scanDurationMs = Math.max(0, Math.round(performance.now() - scanStarted)),
        syncRunIds: string[] = [],
        missingHashAudits = forceFull
          ? [missingHashAudit(sourceUsers, portablePipelineScan, scanResult, scopeLabel, organization)]
          : [];
      if (scanResult.runId) syncRunIds.push(scanResult.runId);
      if (portablePipelineDiagnostics) console.info('R.A.P.T.O.R. Sync performance', portablePipelineDiagnostics);
      for (const moved of retention.moved)
        if (moved.bucket === 'Unaccepted File Format')
          scanResult.rejected.push({
            filename: moved.source.split('/').pop() ?? moved.source,
            path: moved.archived,
            reason:
              'Unaccepted File Format: only PDF evidence or a ZIP containing exactly one PDF is accepted. The file was renamed with REWORK_ in its organization folder.'
          });
      for (const error of retention.errors)
        scanResult.rejected.push({
          filename: error.path.split('/').pop() ?? error.path,
          path: error.path,
          reason: `Archive check failed: ${error.message}`
        });
      // Files that belong to an open SAAR request: never renamed, archived or offered for REWORK (no file is read for this).
      const saarReturnsNow = (hashOnly: readonly ScannedEvidence[] = []) =>
        syncSaarReturns({
          hashOnly,
          evidence: scanResult.evidence,
          rejected: scanResult.rejected,
          requests: sourceSystem.saarRequests ?? [],
          templateNames: heldSaarTemplateNames(sourceSystem.id),
          rootName: h.name,
          digest: item => syncDigests.current.find(item),
          inSaarArchive: insidePermanentSaarArchive,
          formsChecked: isPortableRoot(h)
        });
      let saarReturns = saarReturnsNow();
      const reworkValidatedPaths = new Set(
          [...scanResult.evidence, ...scanResult.rejected].flatMap(item =>
            item.path && insideOrganizationRework(item.path) ? [scanPathKey(item.path)] : []
          )
        ),
        trackReworkValidation = () => {
          for (const item of [...scanResult.evidence, ...scanResult.rejected])
            if (item.path && insideOrganizationRework(item.path)) reworkValidatedPaths.add(scanPathKey(item.path));
        };
      const invalidZipCorrections: ReworkCandidate[] = scanResult.evidence
          .filter(item => {
            if (
              insidePermanentSaarArchive(item.path) ||
              insideOrganizationRework(item.path) ||
              !/\.zip$/i.test(item.filename)
            )
              return false;
            const folderOrganization = organizationFromFolderPath(
              item.path,
              h.name,
              identityFromFilename(item.filename)
            );
            return (
              zipFilenameNeedsRework(item.filename, folderOrganization) &&
              !canonicalEvidenceFilename(item.filename, folderOrganization)
            );
          })
          .map(item => ({
            id: `rework:${item.id}`,
            filename: item.filename,
            path: item.path,
            reason:
              'Invalid ZIP filename: the Last Name, First Name, organization, document type, or full date is missing or unclear. Extract the PDF to Rework and correct the name.',
            ref: item.ref
          })),
        invalidZipPaths = new Set(invalidZipCorrections.map(candidate => scanPathKey(candidate.path)));
      const normalizableByPath = new Map<string, ScannedEvidence>();
      for (const item of scanResult.evidence)
        if (!insidePermanentSaarArchive(item.path) && !invalidZipPaths.has(scanPathKey(item.path)))
          normalizableByPath.set(scanPathKey(item.path), item);
      for (const rejected of scanResult.rejected)
        if (
          (legacyImport || !rejected.unchanged) &&
          rejected.path &&
          !insidePermanentSaarArchive(rejected.path) &&
          !invalidZipPaths.has(scanPathKey(rejected.path)) &&
          rejected.ref &&
          acceptsEvidenceExtension(rejected.filename) &&
          looksLikeEvidenceFilename(rejected.filename)
        )
          normalizableByPath.set(scanPathKey(rejected.path), {
            id: rejected.path,
            path: rejected.path,
            filename: withoutReworkMarker(rejected.filename),
            ref: rejected.ref,
            unchanged: rejected.unchanged
          });
      const filenameRenames = Array.from(normalizableByPath.values())
        .filter(item => !legacy8570MemoFilename(item.filename))
        .map(item => {
          const dateNormalization = normalizeFilenameDate(item.filename),
            dated = dateNormalization?.normalized ?? item.filename,
            identity = identityFromFilename(item.filename),
            deferSaarOrganization =
              filenameMatchesKind(item.filename, 'SAAR') &&
              (!identity ||
                ['LAST', 'FIRST'].includes(identity.last.toUpperCase()) ||
                ['LAST', 'FIRST'].includes(identity.first.toUpperCase())),
            folderOrganization = organizationFromFolderPath(item.path, h.name),
            organizationNormalization =
              deferSaarOrganization || !identity || !artifactKindFromFilename(dated)
                ? undefined
                : normalizeFilenameOrganization(dated, folderOrganization),
            fallbackTarget = organizationNormalization?.normalized ?? dated,
            canonicalTarget =
              deferSaarOrganization || !identity
                ? undefined
                : canonicalEvidenceFilename(fallbackTarget, folderOrganization),
            target = canonicalTarget ?? fallbackTarget,
            reasons = [
              dateNormalization?.changed ? 'date' : '',
              organizationNormalization?.changed ? 'organization folder' : '',
              canonicalTarget && canonicalTarget.toUpperCase() !== fallbackTarget.toUpperCase()
                ? 'canonical artifact format'
                : ''
            ].filter(Boolean);
          return {item, target, folderOrganization, reasons};
        })
        .filter(
          entry =>
            entry.reasons.length > 0 &&
            entry.target.toUpperCase() !== entry.item.filename.toUpperCase() &&
            !saarReturns.has(scanPathKey(entry.item.path))
        );
      const normalizationCollisionPaths = new Set<string>(),
        normalizedSourcePaths = new Set<string>(),
        collisionDrafts: {
          stage: CollisionStage;
          incoming: ScannedEvidence;
          targetPath: string;
          targetFilename: string;
          targetFolder?: string | undefined;
        }[] = [],
        normalizationAudits = run.audits,
        normalizationFailures: ScanRejection[] = [],
        renamedForVerification: ScannedEvidence[] = [];
      run.audits.push(...missingHashAudits);
      let renamedDuringSync = 0;
      // A REWORK-marked file whose unmarked name now passes every storage rule loses the marker and is filed like new intake.
      for (const item of scanResult.evidence.filter(
        entry =>
          insideOrganizationRework(entry.path) &&
          evidenceFilenamePassesStorageGate(
            entry.filename,
            organizationFromFolderPath(entry.path, h.name, identityFromFilename(entry.filename))
          )
      )) {
        throwIfSyncCancelled(controller.signal);
        const previousPath = item.path;
        try {
          const result = await withStorageMutationTimeout(
            `Clearing REWORK from ${item.filename}`,
            () => normalizeEvidenceDate(h, item, item.filename),
            controller.signal
          );
          if (result.collisionPath)
            throw new Error(`${result.collisionPath} already exists, so the corrected file keeps its REWORK marker.`);
          run.apply(item, result);
          normalizationAudits.push(
            `CLEAR REWORK MARKER: ${previousPath} renamed to ${result.path}${atCommitSuffix(result)} after passing every storage rule`
          );
        } catch (error) {
          if (error instanceof SessionLeaseLostError) throw error;
          scanResult.evidence = scanResult.evidence.filter(entry => entry !== item);
          normalizationFailures.push({
            filename: previousPath.split('/').pop() ?? item.filename,
            path: previousPath,
            ref: item.ref,
            reason: `REWORK marker kept: ${errorDetail(error, 'The corrected file could not be renamed.')}`
          });
          normalizationAudits.push(
            errorAuditAction(
              `Clearing the REWORK marker failed for ${previousPath}.`,
              errorDetail(error, 'The corrected file could not be renamed.')
            )
          );
        }
      }
      const queueCollision = (
        stage: CollisionStage,
        incoming: ScannedEvidence,
        targetPath: string,
        targetFilename: string,
        targetFolder?: string
      ) => {
        const incomingPath = scanPathKey(incoming.path),
          target = scanPathKey(targetPath);
        normalizationCollisionPaths.add(incomingPath);
        if (run.waitsForName(stage, incoming, targetPath)) return false;
        if (
          !collisionDrafts.some(
            item => scanPathKey(item.incoming.path) === incomingPath && scanPathKey(item.targetPath) === target
          )
        )
          collisionDrafts.push({stage, incoming, targetPath, targetFilename, targetFolder});
        return true;
      };
      if (filenameRenames.length)
        await runEvidenceMoveBatches(
          filenameRenames,
          batch =>
            withStorageBatchTimeout(
              `Normalizing ${batch.length} evidence filename${batch.length === 1 ? '' : 's'}`,
              signal =>
                normalizeEvidenceDateBatch(
                  h,
                  batch.map(entry => ({candidate: entry.item, target: entry.target})),
                  signal
                ),
              controller.signal
            ),
          (entry, outcome, index) => {
            updateProcessing(
              'Normalizing Evidence Filenames',
              index + 1,
              filenameRenames.length,
              `${entry.item.filename} → ${entry.target}`,
              'files'
            );
            const previousPath = entry.item.path;
            try {
              if (!outcome.ok) throw outcome.error;
              const result = outcome.value;
              if (result.collisionPath)
                queueCollision('Filename Normalization', entry.item, result.collisionPath, entry.target);
              else {
                normalizedSourcePaths.add(scanPathKey(previousPath));
                normalizationAudits.push(
                  `NORMALIZE EVIDENCE FILENAME: ${previousPath} renamed to ${result.path}${atCommitSuffix(result)}; normalized ${entry.reasons.join(' and ')}; organization ${entry.folderOrganization}`
                );
                // A rename keeps the bytes, so the digest follows the file; a later size or time change still means read again.
                syncDigests.current.move(previousPath, result.path);
                run.apply(entry.item, result);
                renamedDuringSync++;
                renamedForVerification.push(entry.item);
              }
            } catch (error) {
              throwIfSyncCancelled(controller.signal);
              const detail = errorDetail(error, 'The evidence filename could not be normalized.');
              normalizationFailures.push({
                filename: entry.item.filename,
                path: previousPath,
                ref: entry.item.ref,
                reason: `Normalization failed: ${detail}`
              });
              normalizationAudits.push(
                errorAuditAction(`Evidence filename normalization failed for ${previousPath}.`, detail)
              );
              console.warn(`Evidence filename normalization failed for ${previousPath}`, error);
            }
          },
          {beforeBatch: () => throwIfSyncCancelled(controller.signal)}
        );
      const syncRenamerCandidates = scanResult.evidence
        .filter(
          item =>
            shouldReadPdfForFilenameNormalization(syncMode, item.unchanged) &&
            !item.encryptedPdf &&
            !insideArchiveTree(item.path) &&
            !insidePermanentSaarArchive(item.path) &&
            !normalizationCollisionPaths.has(scanPathKey(item.path)) &&
            !saarReturns.has(scanPathKey(item.path)) &&
            /\.pdf$/i.test(item.filename) &&
            documentNeedsFilenameNormalization(item.filename, item.path, h.name)
        )
        .slice(0, renamerCandidateLimit);
      if (syncRenamerCandidates.length) {
        updateProcessing(
          'Reading Nonstandard PDF Names and Dates',
          0,
          syncRenamerCandidates.length,
          'Reading each PDF for the name, organization, document type, and date.',
          'files'
        );
        const analyzed = await mapWithConcurrency(
            syncRenamerCandidates,
            renamerReadConcurrency,
            candidate => analyzeRenamerPdf(candidate, sourceUsers, h.name, recognitionAliases, controller.signal),
            {
              signal: controller.signal,
              onCompleted: (completed, total, index) =>
                updateProcessing(
                  'Reading Nonstandard PDF Names and Dates',
                  completed,
                  total,
                  itemAt(syncRenamerCandidates, index).filename,
                  'files'
                )
            }
          ),
          items = analyzed.map(result => result.item),
          plan = renamerProposalState(items);
        for (const result of analyzed)
          if (result.auditDetail) {
            normalizationFailures.push({
              filename: result.item.filename,
              path: result.item.path,
              ref: result.item.ref,
              reason: `Document Renamer analysis skipped: ${result.auditDetail}`
            });
            normalizationAudits.push(
              errorAuditAction(`Sync Document Renamer PDF analysis skipped ${result.item.path}.`, result.auditDetail)
            );
          }
        const eligible = items.filter(item => {
          const target = plan.targets.get(item.id);
          return (
            item.confidence === 'High' &&
            !!target &&
            target.toUpperCase() !== item.filename.toUpperCase() &&
            !plan.duplicateIds.has(item.id)
          );
        });
        await runEvidenceMoveBatches(
          eligible,
          batch =>
            withStorageBatchTimeout(
              `Renaming ${batch.length} PDF${batch.length === 1 ? '' : 's'}`,
              signal =>
                normalizeEvidenceDateBatch(
                  h,
                  batch.map(item => ({
                    candidate: item,
                    target: requiredMapValue(plan.targets, item.id, 'The rename target')
                  })),
                  signal
                ),
              controller.signal
            ),
          (item, outcome, index) => {
            const target = requiredMapValue(plan.targets, item.id, 'The rename target'),
              previousPath = item.path;
            try {
              if (!outcome.ok) throw outcome.error;
              const result = outcome.value;
              if (result.collisionPath) {
                syncDigests.current.forget(previousPath);
                syncDigests.current.forget(result.path);
                queueCollision('Filename Normalization', item, result.collisionPath, target);
              } else {
                // The bytes do not change (SHA-256 checked now, or at Commit), so the digest follows the new name.
                syncDigests.current.move(previousPath, result.path);
                normalizedSourcePaths.add(scanPathKey(previousPath));
                normalizationAudits.push(
                  `SYNC DOCUMENT RENAMER: ${previousPath} renamed to ${result.path}${atCommitSuffix(result)}; content-based document type, identity, authoritative organization, and date rules passed; ${atCommitCheck(result, 'SHA-256 verified')}`
                );
                run.apply(item, result);
                const source = scanResult.evidence.find(
                  candidate => candidate.id === item.id || scanPathKey(candidate.path) === scanPathKey(previousPath)
                );
                if (source && source !== item) applyEvidenceRename(source, result);
                renamedDuringSync++;
                renamedForVerification.push(source ?? item);
              }
            } catch (error) {
              throwIfSyncCancelled(controller.signal);
              const detail = errorDetail(error, 'The Document Renamer rule could not rename this PDF.');
              normalizationFailures.push({
                filename: item.filename,
                path: previousPath,
                ref: item.ref,
                reason: `Document Renamer rename failed: ${detail}`
              });
              normalizationAudits.push(
                errorAuditAction(`Sync Document Renamer rename failed for ${previousPath}.`, detail)
              );
            }
            updateProcessing('Applying Document Renamer Rules', index + 1, eligible.length, item.filename, 'files');
          },
          {beforeBatch: () => throwIfSyncCancelled(controller.signal)}
        );
      }
      const saarReads = new Map<string, SaarReadResult>(),
        saarPreparations = legacyImport
          ? scanResult.evidence
              .filter(
                item =>
                  !insidePermanentSaarArchive(item.path) &&
                  !normalizationCollisionPaths.has(scanPathKey(item.path)) &&
                  !saarReturns.has(scanPathKey(item.path)) &&
                  filenameMatchesKind(item.filename, 'SAAR') &&
                  !validateNewUserSaarFilename(item.filename).valid
              )
              .map(item => {
                const identity = identityFromFilename(item.filename),
                  folderOrganization = organizationFromFolderPath(item.path, h.name, identity),
                  validation = validateNewUserSaarFilename(item.filename, {organization: folderOrganization});
                return {item, folderOrganization, validation};
              })
          : [],
        formSaarPreparations = saarPreparations.filter(
          entry =>
            !entry.validation.valid &&
            canRecoverNewUserSaarFromForm(entry.item.filename, {organization: entry.folderOrganization})
        );
      if (formSaarPreparations.length) {
        updateProcessing(
          'Reading New-User SAAR Identity And Date Fields',
          0,
          formSaarPreparations.length,
          'Reading SAAR form fields. If a form has no Official Email, Sync reads the PDF text later, from the SAAR chosen for each new user.',
          'SAARs'
        );
        const reads = await mapWithConcurrency(
          formSaarPreparations,
          saarReadConcurrency,
          async entry => ({entry, read: await readSaarOnce(entry.item, controller.signal, false)}),
          {
            signal: controller.signal,
            onCompleted: (completed, total, index) =>
              updateProcessing(
                'Reading New-User SAAR Identity And Date Fields',
                completed,
                total,
                `Completed ${completed} of ${total}: ${itemAt(formSaarPreparations, index).item.filename}`,
                'SAARs'
              )
          }
        );
        for (const {entry, read} of reads) saarReads.set(entry.item.id, read);
      }
      for (const entry of saarPreparations) {
        throwIfSyncCancelled(controller.signal);
        const item = entry.item,
          previousPath = item.path,
          read = saarReads.get(item.id),
          accountActionDate = read && saarAccountDate(read),
          disabled = read?.disabledBySigned === true,
          validation = entry.validation.valid
            ? entry.validation
            : validateNewUserSaarFilename(item.filename, {
                identity: read?.identity,
                organization: entry.folderOrganization || read?.organization,
                accountActionDate,
                allowDisabled: disabled
              });
        if (!validation.valid) continue;
        const dateSource = parseDate(item.filename) ? 'filename' : 'signed Part IV account-action date',
          authoritative = {...validation, organization: entry.folderOrganization || validation.organization},
          target = canonicalValidatedSaarFilename(item.filename, authoritative, accountActionDate, disabled);
        if (!target || target.toUpperCase() === item.filename.toUpperCase()) continue;
        try {
          const result = await withStorageMutationTimeout(
            `Normalizing new-user SAAR ${item.filename}`,
            () => normalizeEvidenceDate(h, item, target),
            controller.signal
          );
          if (result.collisionPath) queueCollision('Filename Normalization', item, result.collisionPath, target);
          else {
            normalizedSourcePaths.add(scanPathKey(previousPath));
            renamedDuringSync++;
            renamedForVerification.push(item);
            normalizationAudits.push(
              `NORMALIZE NEW-USER SAAR: ${previousPath} renamed to ${result.path}${atCommitSuffix(result)}; identity ${authoritative.identity.last}, ${authoritative.identity.first}; organization ${authoritative.organization}; role ${authoritative.role}; account status ${disabled ? 'Disabled' : 'Active'}; date ${dateSource}`
            );
            run.apply(item, result);
          }
        } catch (error) {
          throwIfSyncCancelled(controller.signal);
          const detail = errorDetail(error, 'The SAAR filename could not be normalized.');
          normalizationFailures.push({
            filename: item.filename,
            path: previousPath,
            ref: item.ref,
            reason: `SAAR normalization failed: ${detail}`
          });
          normalizationAudits.push(errorAuditAction(`New-user SAAR normalization failed for ${previousPath}.`, detail));
          console.warn(`New-user SAAR normalization failed for ${previousPath}`, error);
        }
      }
      await run.write(sourceSystem.id);
      if (renamedDuringSync && !renamedEvidenceNeedsRescan(renamedForVerification, scanResult.evidence)) {
        keepScanAfterRenames(scanResult, renamedForVerification, normalizedSourcePaths, scanPathKey);
        trackReworkValidation();
      } else if (renamedDuringSync) {
        const earlierRejections = scanResult.rejected;
        lastReported = 0;
        updateProcessing(
          'Verifying Normalized Evidence',
          0,
          undefined,
          `Checking ${renamedDuringSync} renamed file${renamedDuringSync === 1 ? '' : 's'} again.`,
          'files'
        );
        scanResult = await scan(
          scanRoot,
          scanProgress,
          controller.signal,
          [],
          0,
          new Map<string, EvidenceHandle>(),
          [],
          {value: 0},
          [],
          scanRelative,
          forceFull,
          undefined,
          false,
          organization,
          legacyImport
        );
        trackReworkValidation();
        if (scanResult.runId) syncRunIds.push(scanResult.runId);
        const known = new Set(scanResult.rejected.map(item => scanPathKey(item.path ?? item.filename)));
        for (const rejection of earlierRejections) {
          const key = scanPathKey(rejection.path ?? rejection.filename);
          if (!normalizedSourcePaths.has(key) && !known.has(key)) scanResult.rejected.push(rejection);
        }
      }
      // A locked file keeps its name and is retried on the next Sync; it is never offered for REWORK.
      const inUsePaths = new Set<string>();
      if (normalizationFailures.length) {
        const known = new Set(scanResult.rejected.map(item => scanPathKey(item.path ?? item.filename)));
        for (const failure of normalizationFailures) {
          const key = scanPathKey(failure.path ?? failure.filename),
            inUse = isFileInUseError(failure.reason);
          if (inUse) inUsePaths.add(key);
          if (!known.has(key)) scanResult.rejected.push(inUse ? {...failure, reason: fileInUseReason} : failure);
        }
      }
      const activeSaarEvidence = scanResult.evidence.filter(
          item =>
            !item.encryptedPdf &&
            !insidePermanentSaarArchive(item.path) &&
            !saarReturns.has(scanPathKey(item.path)) &&
            requiresSaarFormClassification(item.filename) &&
            (legacyImport || !item.unchanged || insideOrganizationRework(item.path)) &&
            (!insideOrganizationRework(item.path) ||
              evidenceFilenamePassesStorageGate(
                item.filename,
                organizationFromFolderPath(item.path, h.name, identityFromFilename(item.filename))
              ))
        ),
        activeSaarCount = activeSaarEvidence.length;
      if (activeSaarCount) {
        updateProcessing(
          'Checking SAAR Form Structure',
          0,
          activeSaarCount,
          'Flattened SAAR copies are permanently archived; readable fillable forms remain active.',
          'SAARs'
        );
        const flattened = await archiveFlattenedSaars(
          h,
          activeSaarEvidence,
          controller.signal,
          (processed, total, filename) =>
            updateProcessing('Checking SAAR Form Structure', processed, total, filename, 'SAARs'),
          item => syncDigests.current.find(item)?.saarFields?.fillable,
          run.archived
        );
        run.gone(flattened.removedPaths);
        throwIfSyncCancelled(controller.signal);
        const blockedPaths = new Set([
          ...flattened.removedPaths,
          ...flattened.errors.map(item => scanPathKey(item.item.path))
        ]);
        if (blockedPaths.size)
          scanResult.evidence = scanResult.evidence.filter(item => !blockedPaths.has(scanPathKey(item.path)));
        for (const item of flattened.archived)
          scanResult.rejected.push({
            filename: item.source.split('/').pop() ?? item.source,
            path: item.archived,
            reason: `Flattened SAAR: the non-fillable copy was compressed when needed and moved to the permanent organization SAAR Archive${atCommitSuffix(item)}.`
          });
        for (const item of flattened.errors)
          scanResult.rejected.push({
            filename: item.item.filename,
            path: item.item.path,
            ref: item.item.ref,
            reason: `SAAR form classification failed: ${item.message}`
          });
        run.audits.push(
          ...flattened.errors.map(item =>
            errorAuditAction(`Flattened SAAR classification failed for ${item.item.path}.`, item.message)
          )
        );
        await run.write(sourceSystem.id);
      }
      const promotedSourcePaths = new Set<string>(),
        organizationFailurePaths = new Set<string>(),
        organizationMoves = scanResult.evidence
          .filter(
            item => !insidePermanentSaarArchive(item.path) && !normalizationCollisionPaths.has(scanPathKey(item.path))
          )
          .map(item => {
            const folderOrganization = organizationFromFolderPath(
                item.path,
                h.name,
                identityFromFilename(item.filename)
              ),
              legacy8570 = legacy8570MemoFilename(item.filename);
            if (!legacy8570 && !evidenceFilenamePassesStorageGate(item.filename, folderOrganization)) return;
            const kind = legacy8570
                ? '8140 Cert Memo'
                : artifactKinds.find(candidate => filenameMatchesKind(item.filename, candidate)),
              folder = kind && artifactStorageFolder(kind),
              canonicalFolder = folder && organizationArtifactStorageFolder(folder, folderOrganization);
            return folder && canonicalFolder ? {item, kind: kind, folder, canonicalFolder} : undefined;
          })
          .filter(
            (entry): entry is {item: ScannedEvidence; kind: ArtifactKind; folder: string; canonicalFolder: string} =>
              !!entry &&
              entry.item.path.replaceAll('\\', '/').split('/').slice(0, -1).at(-1)?.toUpperCase() !==
                entry.canonicalFolder.toUpperCase()
          ),
        organizationAudits = run.audits,
        promotedForVerification: ScannedEvidence[] = [];
      let promotedRework = 0;
      if (organizationMoves.length) {
        updateProcessing(
          'Organizing Evidence by Document Type',
          0,
          organizationMoves.length,
          organizingEvidenceDetail(isPortableRoot(h)),
          'files'
        );
        await runEvidenceMoveBatches(
          organizationMoves,
          batch =>
            withStorageBatchTimeout(
              `Organizing ${batch.length} evidence file${batch.length === 1 ? '' : 's'}`,
              signal =>
                organizeEvidenceBatch(
                  h,
                  batch.map(entry => ({candidate: entry.item, folder: entry.folder})),
                  signal
                ),
              controller.signal
            ),
          (entry, outcome, index) => {
            const source = entry.item.path,
              fromRework = insideOrganizationRework(source);
            try {
              if (!outcome.ok) throw outcome.error;
              const result = outcome.value;
              if (result.collisionPath) {
                if (
                  queueCollision(
                    'Document-Type Organization',
                    entry.item,
                    result.collisionPath,
                    entry.item.filename,
                    entry.folder
                  )
                )
                  organizationAudits.push(
                    `COLLISION REVIEW: ${source} and ${result.collisionPath} resolve to the same document-type destination; both files preserved`
                  );
              } else if (result.path !== source) {
                promotedSourcePaths.add(scanPathKey(source));
                // The bytes do not change (SHA-256 checked now, or at Commit), so the digest follows the new path.
                syncDigests.current.move(source, result.path);
                run.apply(entry.item, result);
                sourceUsers = followOrganizedFile(sourceUsers, source, result);
                if (fromRework) {
                  promotedRework++;
                  promotedForVerification.push(entry.item);
                }
                organizationAudits.push(
                  `${fromRework ? 'PROMOTE REWORK CORRECTION' : 'ORGANIZE EVIDENCE'}: ${source} moved to ${result.path}${atCommitSuffix(result)}; document type ${entry.kind}; ${atCommitCheck(result, 'strict filename gate and SHA-256 verification passed', 'strict filename gate passed; SHA-256 checked at Commit')}`
                );
              }
            } catch (error) {
              throwIfSyncCancelled(controller.signal);
              organizationFailurePaths.add(scanPathKey(source));
              const detail = errorDetail(error, 'The evidence could not be organized by document type.');
              scanResult.rejected.push({
                filename: entry.item.filename,
                path: source,
                ref: entry.item.ref,
                reason: `${fromRework ? 'Filing the corrected Rework file' : 'Moving the file to its document-type folder'} failed: ${detail}`
              });
              organizationAudits.push(
                errorAuditAction(
                  `${fromRework ? 'Rework promotion' : 'Document-type organization'} failed for ${source}.`,
                  detail
                )
              );
            }
            updateProcessing(
              'Organizing Evidence by Document Type',
              index + 1,
              organizationMoves.length,
              entry.item.filename,
              'files'
            );
          },
          {beforeBatch: () => throwIfSyncCancelled(controller.signal)}
        );
        await run.write(sourceSystem.id);
      }
      if (promotedRework && !renamedEvidenceNeedsRescan(promotedForVerification, scanResult.evidence)) {
        keepScanAfterRenames(scanResult, promotedForVerification, promotedSourcePaths, scanPathKey);
        trackReworkValidation();
      } else if (promotedRework) {
        const earlierRejections = scanResult.rejected,
          organizedEvidence = scanResult.evidence.filter(
            item =>
              !insideOrganizationRework(item.path) &&
              !insideArchiveTree(item.path) &&
              !insidePermanentSaarArchive(item.path)
          );
        lastReported = 0;
        updateProcessing(
          'Verifying Filed Rework Corrections',
          0,
          undefined,
          `Checking ${promotedRework} corrected Rework file${promotedRework === 1 ? '' : 's'} in ${promotedRework === 1 ? 'its' : 'their'} new folder.`,
          'files'
        );
        scanResult = await scan(
          scanRoot,
          scanProgress,
          controller.signal,
          [],
          0,
          new Map<string, EvidenceHandle>(),
          [],
          {value: 0},
          [],
          scanRelative,
          forceFull,
          undefined,
          false,
          organization,
          legacyImport
        );
        if (!forceFull) scanResult.evidence = distinctByPath([...scanResult.evidence, ...organizedEvidence]);
        trackReworkValidation();
        if (scanResult.runId) syncRunIds.push(scanResult.runId);
        const known = new Set(scanResult.rejected.map(item => scanPathKey(item.path ?? item.filename)));
        for (const rejection of earlierRejections) {
          const key = scanPathKey(rejection.path ?? rejection.filename);
          if (!promotedSourcePaths.has(key) && !known.has(key)) scanResult.rejected.push(rejection);
        }
      }
      for (const collision of findLoosePdfZipCollisions(
        scanResult.evidence.filter(
          item => !insidePermanentSaarArchive(item.path) && !insideOrganizationRework(item.path)
        )
      ))
        queueCollision('PDF Compression', collision.pdf, collision.zip.path, collision.zip.filename);
      const collisionEvidenceByPath = new Map(scanResult.evidence.map(item => [scanPathKey(item.path), item]));
      for (const rejected of scanResult.rejected)
        if (rejected.path && rejected.ref && !collisionEvidenceByPath.has(scanPathKey(rejected.path)))
          collisionEvidenceByPath.set(scanPathKey(rejected.path), {
            id: rejected.path,
            path: rejected.path,
            filename: rejected.filename,
            ref: rejected.ref
          });
      const collisionPairs = collisionDrafts
          .map(draft => {
            const existing =
              collisionEvidenceByPath.get(scanPathKey(draft.targetPath)) ??
              (isPortableRoot(h)
                ? {
                    id: draft.targetPath,
                    path: draft.targetPath,
                    filename: draft.targetFilename,
                    ref: {
                      kind: 'portable' as const,
                      systemId: h.systemId,
                      path: draft.targetPath,
                      name: draft.targetFilename
                    }
                  }
                : undefined);
            if (!existing) {
              scanResult.rejected.push({
                filename: draft.incoming.filename,
                path: draft.incoming.path,
                ref: draft.incoming.ref,
                reason: `The existing file at ${draft.targetPath} could not be found. Both files were left unchanged.`
              });
              return;
            }
            const kind =
                artifactKinds.find(
                  value =>
                    filenameMatchesKind(draft.targetFilename, value) ||
                    filenameMatchesKind(draft.incoming.filename, value)
                ) ?? 'Evidence',
              identity = identityFromFilename(draft.targetFilename) || identityFromFilename(draft.incoming.filename),
              organization = organizationFromFolderPath(draft.targetPath, h.name, identity),
              matchingUsers = identity
                ? sourceUsers.filter(
                    user =>
                      identityKey(user.last, user.first) === identityKey(identity.last, identity.first) &&
                      user.organization.toUpperCase() === organization.toUpperCase()
                  )
                : [];
            return {
              ...draft,
              existing,
              kind,
              userId: matchingUsers.length === 1 ? itemAt(matchingUsers, 0).id : undefined
            };
          })
          .filter(
            (
              item
            ): item is {
              stage: CollisionStage;
              incoming: ScannedEvidence;
              existing: ScannedEvidence;
              targetPath: string;
              targetFilename: string;
              targetFolder?: string;
              kind: string;
              userId: string | undefined;
            } => !!item
          ),
        collisionHashTargets = distinctByPath(collisionPairs.flatMap(item => [item.incoming, item.existing])),
        collisionHashes = new Map<string, string>(),
        collisionHashErrors = new Map<string, string>();
      if (collisionHashTargets.length) {
        const hashResults = await mapWithConcurrency(
          collisionHashTargets,
          4,
          async item => {
            try {
              return {item, sha256: await hashPdfOnce(item, controller.signal)};
            } catch (error) {
              throwIfSyncCancelled(controller.signal);
              return {
                item,
                error: errorDetail(error, 'The PDF could not be read to compare it with the file of the same name.')
              };
            }
          },
          {
            signal: controller.signal,
            onCompleted: (completed, total, index) =>
              updateProcessing(
                'Comparing Files With the Same Name',
                completed,
                total,
                itemAt(collisionHashTargets, index).filename,
                'files'
              )
          }
        );
        for (const result of hashResults)
          if (result.sha256 !== undefined) collisionHashes.set(scanPathKey(result.item.path), result.sha256);
          else
            collisionHashErrors.set(
              scanPathKey(result.item.path),
              result.error ?? 'The PDF could not be read for comparison.'
            );
      }
      const collisionCandidates: CollisionCandidate[] = collisionPairs.map((item, index) => {
          const incomingSha256 = collisionHashes.get(scanPathKey(item.incoming.path)),
            existingSha256 = collisionHashes.get(scanPathKey(item.existing.path)),
            errors = [
              collisionHashErrors.get(scanPathKey(item.incoming.path)),
              collisionHashErrors.get(scanPathKey(item.existing.path))
            ].filter(Boolean);
          return {
            id: `collision:${index}:${scanPathKey(item.incoming.path)}`,
            stage: item.stage,
            classification: classifyEvidenceCollision(incomingSha256, existingSha256),
            kind: item.kind,
            userId: item.userId,
            incoming: item.incoming,
            existing: item.existing,
            targetPath: item.targetPath,
            targetFilename: item.targetFilename,
            targetFolder: item.targetFolder,
            incomingSha256,
            existingSha256,
            hashError: errors.join(' ') || undefined
          };
        }),
        collisionReviewPaths = new Set(
          collisionCandidates.flatMap(candidate => [
            scanPathKey(candidate.incoming.path),
            scanPathKey(candidate.existing.path)
          ])
        ),
        collisionIdentityScopes = new Set(
          collisionCandidates.flatMap(candidate => {
            const identity =
              identityFromFilename(candidate.targetFilename) || identityFromFilename(candidate.incoming.filename);
            if (!identity) return [];
            const organization = organizationFromFolderPath(candidate.targetPath, h.name, identity);
            return [identityOrganizationKey(identity.last, identity.first, organization)];
          })
        );
      scanResult.rejected = run
        .withWaitingNames(scanResult.rejected)
        .filter(item => !item.path || !collisionReviewPaths.has(scanPathKey(item.path)));
      const rejectedKeys = new Set(scanResult.rejected.map(item => scanPathKey(item.path ?? item.filename)));
      for (const item of scanResult.evidence.filter(
        item => insideOrganizationRework(item.path) && !collisionReviewPaths.has(scanPathKey(item.path))
      ))
        if (!rejectedKeys.has(scanPathKey(item.path))) {
          scanResult.rejected.push({
            filename: item.filename,
            path: item.path,
            reason: reworkNotFiledReason(
              evidenceFilenamePassesStorageGate(
                item.filename,
                organizationFromFolderPath(item.path, h.name, identityFromFilename(item.filename))
              )
            )
          });
          rejectedKeys.add(scanPathKey(item.path));
        }
      const activeEvidence = scanResult.evidence.filter(
          item =>
            !insidePermanentSaarArchive(item.path) &&
            !insideOrganizationRework(item.path) &&
            !invalidZipPaths.has(scanPathKey(item.path)) &&
            !organizationFailurePaths.has(scanPathKey(item.path)) &&
            !normalizationCollisionPaths.has(item.path.replaceAll('\\', '/').toUpperCase()) &&
            evidenceFilenamePassesStorageGate(
              item.filename,
              organizationFromFolderPath(item.path, h.name, identityFromFilename(item.filename))
            )
        ),
        encryptedFilenameOverrideCount = activeEvidence.filter(item => item.encryptedPdf).length,
        files = activeEvidence.map(item => item.filename),
        evidenceByIdentity = indexEvidenceByIdentity(activeEvidence);
      const saarAccountGroups = new Map<
        string,
        {
          path: string;
          filename: string;
          identity: {last: string; first: string};
          organization: string;
          role: 'General' | 'Privileged';
          privilegedTypes: string[];
        }[]
      >();
      const skipAccountStatePath = (path: string) =>
          insideArchiveTree(path) || insidePermanentSaarArchive(path) || insideOrganizationRework(path),
        preflightDisabledSaars = preflightArchivedDisabledSaars(retention.moved, skipAccountStatePath);
      for (const evidence of [
        ...scanResult.evidence.map(item => ({path: item.path, folderPath: item.path, filename: item.filename})),
        ...preflightDisabledSaars
      ]) {
        if (skipAccountStatePath(evidence.folderPath) || !filenameMatchesKind(evidence.filename, 'SAAR')) continue;
        const identity = identityFromFilename(evidence.filename),
          folderOrganization = organizationFromFolderPath(evidence.folderPath, h.name, identity);
        if (!accountStateSaarPassesStorageGate(evidence.filename, folderOrganization)) continue;
        const validation = validateNewUserSaarFilename(evidence.filename, {
          organization: folderOrganization,
          allowDisabled: true
        });
        if (!validation.valid) continue;
        const candidate = {
            path: evidence.path,
            filename: evidence.filename,
            ...validation,
            organization: folderOrganization || validation.organization
          },
          key = identityOrganizationKey(validation.identity.last, validation.identity.first, candidate.organization),
          group = saarAccountGroups.get(key);
        if (group) group.push(candidate);
        else saarAccountGroups.set(key, [candidate]);
      }
      const saarAccountSelections = new Map<
          string,
          {
            path: string;
            filename: string;
            identity: {last: string; first: string};
            organization: string;
            role: 'General' | 'Privileged';
            privilegedTypes: string[];
          }
        >(),
        saarAccountConflicts: IdentityConflict[] = [];
      for (const [key, group] of saarAccountGroups) {
        const organizations = new Set(group.map(item => item.organization.toUpperCase()));
        if (organizations.size > 1) {
          saarAccountConflicts.push({
            identity: key,
            detail:
              'This person has SAAR history in more than one organization. Sync will not match disabled-account SAARs until you resolve this.',
            files: group.map(item => item.path)
          });
          continue;
        }
        const state = newestSaarAccountState(group.map(item => item.filename)),
          selected =
            state &&
            group.find(
              item => item.filename === state.filename && disabledSaarFilename(item.filename) === state.disabled
            );
        if (selected) saarAccountSelections.set(key, selected);
      }
      const sourceIdentityCounts = new Map<string, number>(),
        sourceEmailCounts = new Map<string, number>();
      for (const user of sourceUsers) {
        const key = identityOrganizationKey(user.last, user.first, user.organization),
          email = user.email.trim().toUpperCase();
        sourceIdentityCounts.set(key, (sourceIdentityCounts.get(key) ?? 0) + 1);
        if (email) sourceEmailCounts.set(email, (sourceEmailCounts.get(email) ?? 0) + 1);
      }
      const disabledStatusUpdates: DisabledStatusUpdate[] = [],
        reactivationCandidates: ReactivationCandidate[] = [];
      sourceUsers = sourceUsers.map(user => {
        const key = identityOrganizationKey(user.last, user.first, user.organization),
          email = user.email.trim().toUpperCase(),
          selected = saarAccountSelections.get(key),
          state =
            selected &&
            newestSaarAccountState(
              requiredMapValue(saarAccountGroups, key, 'The SAAR account group').map(item => item.filename)
            );
        if (
          sourceIdentityCounts.get(key) !== 1 ||
          (email && sourceEmailCounts.get(email) !== 1) ||
          !selected ||
          !shouldDisableUserFromSaarState(user, state)
        )
          return user;
        disabledStatusUpdates.push({
          userId: user.id,
          filename: selected.filename,
          userLabel: `${user.last}, ${user.first}`
        });
        const change: ChangeRecord = {
          timestamp: new Date().toISOString(),
          actor: currentActor(),
          action: 'Disable user from newest SAAR status',
          description: `The newest dated SAAR is marked DISABLED: ${selected.filename}`,
          rolesBefore: [...user.roles],
          rolesAfter: [...user.roles],
          files: [selected.filename]
        };
        return {...disableUserPatch(user), changes: [...(user.changes ?? []), change]};
      });
      const existingIdentityGroups = new Map<string, UserRecord[]>(),
        sourceUsersById = new Map(sourceUsers.map(user => [user.id, user]));
      for (const user of sourceUsers) {
        const key = identityOrganizationKey(user.last, user.first, user.organization),
          group = existingIdentityGroups.get(key);
        if (group) group.push(user);
        else existingIdentityGroups.set(key, [user]);
      }
      const existingEmailGroups = new Map<string, UserRecord[]>();
      for (const user of sourceUsers) {
        const email = user.email.trim().toUpperCase();
        if (!email) continue;
        const group = existingEmailGroups.get(email);
        if (group) group.push(user);
        else existingEmailGroups.set(email, [user]);
      }
      const duplicateIdentityGroups = Array.from(existingIdentityGroups.entries()).filter(
          ([, group]) => group.length > 1
        ),
        duplicateEmailGroups = Array.from(existingEmailGroups.entries()).filter(([, group]) => group.length > 1),
        conflictingIdentityScopes = new Set([
          ...duplicateIdentityGroups.map(([key]) => key),
          ...duplicateEmailGroups.flatMap(([, group]) =>
            group.map(user => identityOrganizationKey(user.last, user.first, user.organization))
          )
        ]),
        identityConflicts: IdentityConflict[] = [
          ...saarAccountConflicts,
          ...duplicateIdentityGroups.map(([, group]) => ({
            identity: `${itemAt(group, 0).last}, ${itemAt(group, 0).first} · ${itemAt(group, 0).organization}`,
            detail: `${group.length} user records share this Last Name, First Name, and Organization. Sync will not match evidence to them until you correct the duplicates.`,
            files: group.map(
              user => `${user.last}, ${user.first} · ${user.organization} · ${user.email} · ${accountStateLabel(user)}`
            )
          })),
          ...duplicateEmailGroups.map(([email, group]) => ({
            identity: email,
            detail: mixesEnabledAndDisabled(group)
              ? `The same Official Email is on ${accountStatesWithArticles(group)} user record. Sync will not change these records until you resolve this.`
              : 'The same Official Email is on more than one user record. Sync will not match evidence to them until you resolve this.',
            files: group.map(user => `${user.last}, ${user.first} · ${user.organization} · ${accountStateLabel(user)}`)
          }))
        ];
      const candidates: SyncCandidate[] = [];
      updateProcessing('Matching Existing User Records', 0, sourceUsers.length, undefined, 'users');
      for (const [userIndex, u] of sourceUsers.entries()) {
        throwIfSyncCancelled(controller.signal);
        if (conflictingIdentityScopes.has(identityOrganizationKey(u.last, u.first, u.organization))) continue;
        const possible = matchingEvidenceForUser(evidenceByIdentity, u, (item, user) =>
          organizationFromFolderPath(item.path, h.name, {last: user.last, first: user.first})
        );
        for (const kind of requiredKinds(u)) {
          if (u.disabled && kind === 'SAAR') continue;
          const currentArtifact = newestArtifactFor(u, kind),
            current = currentArtifact?.filename ?? '',
            match = preferCommittedNamesake(
              newestMatch(possible, kind, item => item.filename),
              possible,
              currentArtifact,
              kind,
              item => item.filename
            ),
            committedNamesake = match ? committedNamesakeFrom(currentArtifact, match.filename) : undefined,
            organization = match
              ? organizationFromFolderPath(match.path, h.name, {last: u.last, first: u.first})
              : undefined,
            contentChanged =
              match && match.filename === current
                ? contentChangedFrom(currentArtifact, syncDigests.current.find(match))
                : undefined;
          if (
            match &&
            (match.filename !== current ||
              contentChanged ||
              (organization && organization.trim().toUpperCase() !== u.organization.trim().toUpperCase()))
          ) {
            const preview = {
              ...u,
              organization: organization ?? u.organization,
              artifacts: [
                ...u.artifacts.filter(a => canonicalArtifactKind(a.kind) !== kind),
                {kind, filename: match.filename}
              ]
            };
            candidates.push({
              id: `${u.id}:${kind}`,
              userId: u.id,
              kind,
              filename: match.filename,
              path: match.path,
              status: statusFor(preview, kind),
              organization,
              ...(contentChanged ? {contentChanged} : {}),
              ...(committedNamesake ? {committedNamesake} : {})
            });
          }
        }
        const processed = userIndex + 1;
        if (processed === sourceUsers.length || processed === 1 || processed % 25 === 0)
          updateProcessing(
            'Matching Existing User Records',
            processed,
            sourceUsers.length,
            `${candidates.length} possible evidence update${candidates.length === 1 ? '' : 's'} found.`,
            'users'
          );
      }
      const existingByScope = new Map(
          Array.from(existingIdentityGroups.entries())
            .filter(([, group]) => group.length === 1)
            .map(([key, group]) => [key, group[0]])
        ),
        existingIdentityScopes = new Set(existingIdentityGroups.keys()),
        formMatchedSources = new Set<string>(),
        saarGroups = new Map<
          string,
          {
            evidence: ScannedEvidence;
            filename: string;
            identity: {last: string; first: string};
            organization: string;
            role: 'General' | 'Privileged';
            privilegedTypes: string[];
          }[]
        >(),
        newUserCorrections: {evidence: ScannedEvidence; reason: string}[] = [];
      for (const evidence of activeEvidence) {
        throwIfSyncCancelled(controller.signal);
        const filename = evidence.filename;
        if (!filenameMatchesKind(filename, 'SAAR')) continue;
        if (disabledSaarFilename(filename)) continue;
        const filenameIdentity = identityFromFilename(filename);
        const filenameFolderOrganization = organizationFromFolderPath(evidence.path, h.name, filenameIdentity);
        let validation = validateNewUserSaarFilename(filename, {organization: filenameFolderOrganization}),
          read = saarReads.get(evidence.id);
        if (!validation.valid && canRecoverNewUserSaarFromForm(filename, {organization: filenameFolderOrganization})) {
          read ??= await readSaarOnce(evidence, controller.signal, false);
          saarReads.set(evidence.id, read);
          validation = validateNewUserSaarFilename(filename, {
            identity: read.identity,
            organization: filenameFolderOrganization || read.organization,
            accountActionDate: saarAccountDate(read),
            allowDisabled: read.disabledBySigned === true
          });
        }
        if (!validation.valid) {
          newUserCorrections.push({evidence, reason: read?.error ?? validation.reason});
          continue;
        }
        validation = {
          ...validation,
          organization:
            organizationFromFolderPath(evidence.path, h.name, validation.identity) || validation.organization
        };
        if (saarReads.has(evidence.id)) formMatchedSources.add(filename);
        const key = identityOrganizationKey(
          validation.identity.last,
          validation.identity.first,
          validation.organization
        );
        if (conflictingIdentityScopes.has(key) || collisionIdentityScopes.has(key)) continue;
        const existing = existingByScope.get(key);
        if (existing) {
          read ??= await readSaarOnce(evidence, controller.signal, !existing.email.trim());
          saarReads.set(evidence.id, read);
          const currentArtifact = newestArtifactFor(existing, 'SAAR'),
            current = currentArtifact?.filename ?? '',
            contentChanged =
              filename === current
                ? contentChangedFrom(currentArtifact, syncDigests.current.find(evidence))
                : undefined,
            committedNamesake = committedNamesakeFrom(currentArtifact, filename),
            organization = validation.organization,
            candidateId = `${existing.id}:SAAR`,
            filenameAccount = saarAccountMetadata(validation.role, validation.privilegedTypes),
            detectedAccount = saarAccountMetadataUpdate(
              existing,
              filenameAccount.roles,
              filenameAccount.privilegedTypes
            ),
            accountChanged = detectedAccount.changed;
          if (organization.toUpperCase() !== existing.organization.toUpperCase()) {
            identityConflicts.push({
              identity: key,
              detail: `The SAAR organization ${organization} conflicts with the organization ${existing.organization} on the user record. Sync will not match this SAAR until you resolve this.`,
              files: [filename, `${existing.last}, ${existing.first} · ${existing.organization} · ${existing.email}`]
            });
            continue;
          }
          if (existing.disabled && saarAccountSelections.get(key)?.filename !== filename) continue;
          const reactivation = existing.disabled ? reactivationSaarEligibility(existing, filename) : undefined;
          if (existing.disabled && !reactivation?.eligible) {
            identityConflicts.push({
              identity: key,
              detail: `An active SAAR matches a Disabled user record, but Sync did not propose a Re-enable: ${reactivation?.reason ?? 'the account dates could not be compared'} The account remains Disabled.`,
              files: [
                filename,
                `${existing.last}, ${existing.first} · ${existing.organization} · ${existing.email} · Disabled`
              ]
            });
            continue;
          }
          let detectedEmail = '';
          if (!existing.email.trim()) {
            const proposedEmail = oneLine(read.email);
            if (validEmail(proposedEmail)) {
              const otherOwners = (existingEmailGroups.get(proposedEmail.toUpperCase()) ?? []).filter(
                user => user.id !== existing.id
              );
              if (otherOwners.length)
                identityConflicts.push({
                  identity: proposedEmail,
                  detail:
                    'The SAAR Official Email belongs to another user record. The SAAR can still be reviewed, but the email was not applied automatically.',
                  files: [
                    filename,
                    ...otherOwners.map(
                      user => `${user.last}, ${user.first} · ${user.organization} · ${accountStateLabel(user)}`
                    )
                  ]
                });
              else detectedEmail = proposedEmail;
            }
          }
          const emailForTags = detectedEmail || existing.email,
            detectedAffiliations = read.designation
              ? withSaarDesignationAffiliation(existing.affiliatedOrganizations, read.designation)
              : derivedAffiliatedOrganizations({...existing, email: emailForTags}),
            affiliationsChanged = detectedAffiliations.join('\0') !== existing.affiliatedOrganizations.join('\0');
          if (filename !== current || contentChanged || detectedEmail || accountChanged || affiliationsChanged) {
            const preview = {
              ...existing,
              roles: detectedAccount.roles,
              privilegedTypes: detectedAccount.privilegedTypes,
              artifacts: [
                ...existing.artifacts.filter(a => canonicalArtifactKind(a.kind) !== 'SAAR'),
                {kind: 'SAAR', filename}
              ]
            };
            addSaarCandidate(candidates, {
              id: candidateId,
              userId: existing.id,
              kind: 'SAAR',
              filename,
              path: evidence.path,
              status: statusFor(preview, 'SAAR'),
              organization,
              roles: detectedAccount.roles,
              privilegedTypes: detectedAccount.privilegedTypes,
              affiliatedOrganizations: detectedAffiliations,
              extractionProvenance: saarExtractionProvenance(read, filename, organization),
              ...(detectedEmail ? {email: detectedEmail} : {}),
              ...(contentChanged ? {contentChanged} : {}),
              ...(committedNamesake ? {committedNamesake} : {})
            });
          }
          if (existing.disabled && reactivation?.eligible && reactivation.activeDate && reactivation.disabledDate)
            reactivationCandidates.push({
              userId: existing.id,
              candidateId,
              filename,
              userLabel: `${existing.last}, ${existing.first}`,
              activeDate: reactivation.activeDate.toISOString().slice(0, 10),
              disabledDate: reactivation.disabledDate.toISOString().slice(0, 10)
            });
          continue;
        }
        const group = saarGroups.get(key),
          item = {evidence, filename, ...validation};
        if (group) group.push(item);
        else saarGroups.set(key, [item]);
      }
      const newUsers: SyncNewUser[] = [],
        notProposedScopes = deletedUserScopes(sourceSystem);
      updateProcessing('Validating New-User SAARs', 0, saarGroups.size, undefined, 'SAARs');
      let groupIndex = 0;
      for (const [key, saarFiles] of saarGroups) {
        throwIfSyncCancelled(controller.signal);
        groupIndex++;
        updateProcessing(
          'Validating New-User SAARs',
          groupIndex,
          saarGroups.size,
          `${newUsers.length} proposed new user${newUsers.length === 1 ? '' : 's'} passed validation.`,
          'SAARs'
        );
        if (existingIdentityScopes.has(key) || collisionIdentityScopes.has(key)) continue;
        if (newestSaarAccountState(saarAccountGroups.get(key)?.map(item => item.filename) ?? [])?.disabled) continue;
        const organizations = new Set(saarFiles.map(item => item.organization.toUpperCase())),
          roles = new Set(
            saarFiles.map(
              item =>
                `${item.role}:${item.privilegedTypes
                  .map(type => type.toUpperCase())
                  .sort()
                  .join(',')}`
            )
          );
        const readNewUserSaar = async (evidence: ScannedEvidence) => {
          const cached = saarReads.get(evidence.id),
            read =
              cached?.email || cached?.emailRecoveryAttempted
                ? cached
                : await readSaarOnce(evidence, controller.signal, true);
          saarReads.set(evidence.id, read);
          return read;
        };
        if (organizations.size > 1 || roles.size > 1) {
          // Another record with one of these Official Emails can be this person under a former name.
          let emailTaken = false;
          for (const {evidence} of saarFiles) {
            const {email} = await readNewUserSaar(evidence);
            if (existingEmailGroups.has(email.trim().toUpperCase())) emailTaken = true;
          }
          if (emailTaken) notProposedScopes.add(key);
          identityConflicts.push({
            identity: key,
            detail: emailTaken
              ? 'These SAARs name different roles or privileged types, and an Official Email on them belongs to another user record. Sync did not propose a new user.'
              : 'These SAARs name different roles or privileged types, so Sync did not use them. If the person has supporting documents, they are proposed as a new user with SAAR Missing; a refused file name that begins with their name can propose them too.',
            files: saarFiles.map(item => item.filename)
          });
          continue;
        }
        const selected = newestMatch(saarFiles, 'SAAR', item => item.filename);
        if (!selected) continue;
        const source = selected.filename,
          emailResult = await readNewUserSaar(selected.evidence);
        const emailAdmission = saarEmailAdmission(emailResult);
        if (!emailAdmission.allowed) {
          newUserCorrections.push({evidence: selected.evidence, reason: emailAdmission.reason});
          continue;
        }
        const officialEmail = emailAdmission.email.toUpperCase(),
          emailMatches = officialEmail ? (existingEmailGroups.get(officialEmail) ?? []) : [];
        if (emailMatches.length) {
          const statusConflict = emailMatches.some(user => user.disabled),
            identityConflict = emailMatches.some(
              user => identityOrganizationKey(user.last, user.first, user.organization) !== key
            );
          identityConflicts.push({
            identity: emailAdmission.email,
            detail: statusConflict
              ? 'This SAAR Official Email belongs to a Disabled user record. Sync will not create an Active user record or re-enable the account automatically.'
              : identityConflict
                ? 'This SAAR Official Email belongs to a user record for a different person. Sync did not propose a new user.'
                : 'This SAAR Official Email already belongs to a user record. Sync did not propose a duplicate user.',
            files: [
              selected.filename,
              ...emailMatches.map(
                user => `${user.last}, ${user.first} · ${user.organization} · ${accountStateLabel(user)}`
              )
            ]
          });
          notProposedScopes.add(key);
          continue;
        }
        const formAffiliations = normalizeAffiliatedOrganizations([emailResult.organization ?? '']).filter(
            value => value.toUpperCase() !== selected.organization.toUpperCase()
          ),
          detectedAffiliations = emailResult.designation
            ? withSaarDesignationAffiliation(formAffiliations, emailResult.designation)
            : derivedAffiliatedOrganizations({
                organization: selected.organization,
                email: emailAdmission.email,
                affiliatedOrganizations: formAffiliations
              }),
          record: UserRecord = {
            id: uid(),
            systemId: sourceSystem.id,
            organization: selected.organization,
            affiliatedOrganizations: detectedAffiliations,
            last: selected.identity.last,
            first: selected.identity.first,
            middle: emailResult.identity?.middle ?? '',
            email: emailAdmission.email,
            disabled: false,
            roles: [selected.role],
            privilegedUsernames: [],
            privilegedTypes: normalizePrivilegedTypes(selected.privilegedTypes),
            artifacts: [],
            extractionProvenance: saarExtractionProvenance(emailResult, selected.filename, selected.organization)
          };
        record.artifacts = proposedNewUserArtifacts(files, record, requiredKinds(record), source).map(artifact => {
          const matches = activeEvidence.filter(
            item =>
              item.filename.toUpperCase() === artifact.filename.toUpperCase() &&
              organizationFromFolderPath(item.path, h.name, identityFromFilename(item.filename)).toUpperCase() ===
                record.organization.toUpperCase()
          );
          return matches.length === 1 ? {...artifact, path: itemAt(matches, 0).path} : artifact;
        });
        newUsers.push({
          id: record.id,
          record,
          source,
          emailRequired: !emailAdmission.missingOfficialEmail,
          missingOfficialEmail: emailAdmission.missingOfficialEmail,
          encryptedFilenameOverride: !!emailResult.encryptedFilenameOverride
        });
        updateProcessing(
          'Validating New-User SAARs',
          groupIndex,
          saarGroups.size,
          `${newUsers.length} proposed new user${newUsers.length === 1 ? '' : 's'} passed validation.`,
          'SAARs'
        );
      }
      for (const [key, selected] of saarAccountSelections) {
        const state = newestSaarAccountState(
          requiredMapValue(saarAccountGroups, key, 'The SAAR account group').map(item => item.filename)
        );
        if (
          !state?.disabled ||
          existingIdentityScopes.has(key) ||
          collisionIdentityScopes.has(key) ||
          newUsers.some(
            item => identityOrganizationKey(item.record.last, item.record.first, item.record.organization) === key
          )
        )
          continue;
        // A new record, so there is no accountStatus to drop; it still disables through the one helper.
        const record = disableUserPatch<UserRecord>({
          id: uid(),
          systemId: sourceSystem.id,
          organization: selected.organization,
          affiliatedOrganizations: [],
          last: selected.identity.last,
          first: selected.identity.first,
          middle: '',
          email: '',
          disabled: false,
          roles: [selected.role],
          privilegedUsernames: [],
          privilegedTypes: normalizePrivilegedTypes(selected.privilegedTypes),
          artifacts: [{kind: 'SAAR', filename: selected.filename, path: selected.path}],
          extractionProvenance: filenameExtractionProvenance(
            selected.filename,
            'Historical disabled account identity parsed from the canonical SAAR filename.',
            'Account type parsed from the canonical SAAR filename.'
          ),
          changes: [
            {
              timestamp: new Date().toISOString(),
              actor: currentActor(),
              action: 'Create disabled historical user from newest SAAR status',
              description: `The newest dated SAAR is marked DISABLED: ${selected.filename}`,
              rolesBefore: [],
              rolesAfter: [selected.role],
              files: [selected.filename]
            }
          ],
          exceptions: []
        });
        newUsers.push({
          id: record.id,
          record,
          source: `Disabled SAAR history: ${selected.filename}`,
          emailRequired: false
        });
      }
      const proposedNewUserScopes = new Set(
        newUsers.map(item => identityOrganizationKey(item.record.last, item.record.first, item.record.organization))
      );
      // Readable PDFs whose names fail the filename gate, REWORK-marked ones included.
      const incompletePdfs = scanResult.evidence.filter(
        item =>
          !insidePermanentSaarArchive(item.path) &&
          !normalizationCollisionPaths.has(scanPathKey(item.path)) &&
          pdfFilenameNeedsRework(
            item.filename,
            organizationFromFolderPath(item.path, h.name, identityFromFilename(item.filename))
          )
      );
      newUsers.push(
        ...documentOnlyUsers(activeEvidence, {
          nameOnly: incompletePdfs.filter(item => !saarReturns.has(scanPathKey(item.path))),
          proposed: newUsers.map(item => item.record),
          organizations: sourceUsers.map(user => user.organization),
          systemId: sourceSystem.id,
          newId: uid,
          organizationOf: (item, identity) => organizationFromFolderPath(item.path, h.name, identity),
          excluded: key =>
            [existingIdentityScopes, proposedNewUserScopes, collisionIdentityScopes, notProposedScopes].some(scopes =>
              scopes.has(key)
            )
        })
      );
      for (const item of newUsers) {
        const possibleMatches = newUserPossibleMatches(item, sourceUsers);
        if (possibleMatches.length) item.possibleMatches = possibleMatches;
      }
      // Worked out again after Sync's rescans, so matched files stay out of ARCHIVE and every REWORK source.
      // Correctly named SAARs headed for REWORK leave it only when their bytes equal a copy stored on an open request.
      saarReturns = saarReturnsNow(
        newUserCorrections.flatMap(item => (insideOrganizationRework(item.evidence.path) ? [] : [item.evidence]))
      );
      const notSaarReturn = (candidate: {path: string}) => !saarReturns.has(scanPathKey(candidate.path));
      const correctionFilenames = new Set(newUserCorrections.map(item => item.evidence.filename)),
        evidenceFiles = files.filter(looksLikeEvidenceFilename),
        knownUsers = [...sourceUsers, ...newUsers.map(item => item.record)],
        unmatched = evidenceFiles.filter(
          filename =>
            !filenameMatchesKind(filename, 'SAAR') &&
            !correctionFilenames.has(filename) &&
            !formMatchedSources.has(filename) &&
            !knownUsers.some(u => filenameIdentityMatches(filename, u))
        ),
        duplicateCandidates = duplicateArchiveCandidates(
          sourceUsers.filter(
            user => !conflictingIdentityScopes.has(identityOrganizationKey(user.last, user.first, user.organization))
          ),
          activeEvidence,
          candidates,
          h.name
        ).filter(notSaarReturn),
        incompleteActivePdfCorrections = incompletePdfs
          .filter(item => !insideOrganizationRework(item.path))
          .map(item => {
            const kind = artifactKinds.find(candidate => filenameMatchesKind(item.filename, candidate));
            return {
              id: `rework:${item.id}`,
              filename: item.filename,
              path: item.path,
              reason: kind
                ? `Recognized as ${kind}, but the filename does not follow the required format Last_First_(ORG)_Document_DDMMMYYYY.`
                : 'Unidentified PDF: the filename does not name a supported document type.',
              ref: item.ref
            };
          });
      const correctionSources: ReworkCandidate[] = [
          ...invalidZipCorrections,
          ...newUserCorrections
            .filter(item => !insideOrganizationRework(item.evidence.path))
            .map(item => ({
              id: `rework:${item.evidence.id}`,
              filename: item.evidence.filename,
              path: item.evidence.path,
              reason: item.reason,
              ref: item.evidence.ref
            })),
          ...incompleteActivePdfCorrections,
          ...scanResult.rejected.flatMap(({filename, path, reason, ref}) =>
            filename.toLowerCase().endsWith('.pdf') && path && !insideOrganizationRework(path) && ref
              ? [{id: `rework:${path}`, filename, path, reason, ref}]
              : []
          )
        ].filter(notSaarReturn),
        archiveCandidates = distinctByPath(duplicateCandidates).filter(
          candidate => !inUsePaths.has(scanPathKey(candidate.path))
        ),
        reworkCandidates = distinctByPath(correctionSources).filter(
          candidate => !inUsePaths.has(scanPathKey(candidate.path))
        ),
        saarRequestReturns = [...saarReturns.values()],
        excludedCleanupPaths = [
          ...normalizationFailures.flatMap(failure =>
            failure.path && inUsePaths.has(scanPathKey(failure.path)) ? [failure.path] : []
          ),
          ...archiveCandidates.map(candidate => candidate.path),
          ...reworkCandidates.map(candidate => candidate.path),
          ...collisionCandidates.flatMap(candidate => [candidate.incoming.path, candidate.existing.path])
        ];
      throwIfSyncCancelled(controller.signal);
      const zipCandidates =
        forceFull || legacyImport
          ? []
          : selectLoosePdfCleanupCandidates(
              activeEvidence,
              knownUsers.filter(
                user =>
                  !conflictingIdentityScopes.has(identityOrganizationKey(user.last, user.first, user.organization))
              ),
              (item, user) =>
                filenameIdentityMatches(item.filename, user) &&
                requiredKinds(user).some(kind => filenameMatchesKind(item.filename, kind)),
              excludedCleanupPaths,
              item => insideActiveOrganizationFolder(item.path, h.name)
            ).map(item => ({id: `zip:${item.id}`, filename: item.filename, path: item.path, ref: item.ref}));
      const duplicateReviewKeys = new Set<string>();
      for (const candidate of archiveCandidates) {
        const user = sourceUsersById.get(candidate.userId);
        if (user) duplicateReviewKeys.add(identityKey(user.last, user.first));
      }
      const duplicateHashTargets = activeEvidence.filter(item => {
        const identity = identityFromFilename(item.filename);
        return identity && duplicateReviewKeys.has(identityKey(identity.last, identity.first));
      });
      const hashedEvidence: {filename: string; path: string; sha256: string}[] = [];
      if (duplicateHashTargets.length) {
        const hashResults = await mapWithConcurrency(
          duplicateHashTargets,
          4,
          async item => {
            try {
              return {item, sha256: await hashPdfOnce(item, controller.signal)};
            } catch (error) {
              throwIfSyncCancelled(controller.signal);
              return {item, error: errorDetail(error, 'Duplicate-content hashing could not read this file.')};
            }
          },
          {
            signal: controller.signal,
            onCompleted: (completed, total, index) =>
              updateProcessing(
                'Checking Duplicate PDF Content',
                completed,
                total,
                `Completed ${completed} of ${total}: ${itemAt(duplicateHashTargets, index).filename}`,
                'files'
              )
          }
        );
        for (const result of hashResults)
          if (result.sha256 !== undefined)
            hashedEvidence.push({filename: result.item.filename, path: result.item.path, sha256: result.sha256});
          else
            normalizationAudits.push(
              errorAuditAction(
                `Duplicate-content hashing skipped ${result.item.path}.`,
                result.error ?? 'The file could not be hashed.'
              )
            );
      }
      const contentDuplicates = duplicateContentGroups(hashedEvidence),
        externalSharedAdditions = activeEvidence.filter(item => item.externalSharedAddition),
        nextSystems = [...baseSystems.filter(s => s.id !== sourceSystem.id), sourceSystem],
        nextUsers = [...baseUsers.filter(u => u.systemId !== sourceSystem.id), ...sourceUsers],
        review = {
          baseSaveGeneration: saveGenerations.current(sourceSystem.id),
          systemId: sourceSystem.id,
          handle: h,
          mode: syncMode,
          fullRescan: forceFull,
          organization,
          syncRunIds: Array.from(new Set(syncRunIds)),
          scanned: scanResult.scanned,
          unchanged: scanResult.unchanged,
          validated: scanResult.validated,
          ignored: scanResult.ignored,
          scanDurationMs,
          systems: nextSystems,
          users: nextUsers,
          evidence: activeEvidence,
          externalSharedAdditions,
          candidates,
          archiveCandidates,
          zipCandidates,
          reworkCandidates,
          ...run.review(),
          saarRequestReturns,
          collisionCandidates,
          newUsers,
          disabledStatusUpdates,
          preflightDisabledSaars: preflightDisabledSaars.map(({path, filename}) => ({path, filename})),
          reactivationCandidates,
          unmatched,
          rejected: scanResult.rejected,
          contentDuplicates,
          identityConflicts
        },
        retentionSummary = retention.moved.length
          ? ` Archive check moved ${retention.moved.length} administrative or misplaced file${retention.moved.length === 1 ? '' : 's'}. File age alone did not remove any evidence.`
          : '',
        retentionModeSummary =
          retention.dailyFullSweep === false
            ? ` The daily Archive check already ran; ${retention.unchangedSkipped ?? 0} unchanged file${retention.unchangedSkipped === 1 ? ' was' : 's were'} skipped.`
            : ' Archive check completed.',
        preservedCount = retention.preserved?.length ?? 0,
        preservationSummary = preservedCount
          ? ` Preserved ${preservedCount} operator-marked Incomplete file${preservedCount === 1 ? '' : 's'} for manual review; no file was automatically deleted.`
          : '',
        reworkSummary = legacyImport
          ? ` ${reworkValidatedPaths.size} REWORK file${reworkValidatedPaths.size === 1 ? ' was' : 's were'} fully revalidated.`
          : ' Unchanged REWORK files were not rechecked.',
        promotionSummary = promotedRework
          ? ` ${promotedRework} corrected Rework file${promotedRework === 1 ? ' was' : 's were'} renamed if needed, filed, and checked against user records.`
          : '',
        encryptedSummary = encryptedFilenameOverrideCount
          ? ` ${encryptedFilenameOverrideCount} encrypted PDF${encryptedFilenameOverrideCount === 1 ? ' was' : 's were'} accepted on a complete filename alone; contents were not checked.`
          : '',
        externalSummary = externalSharedAdditions.length
          ? ` Warning: ${externalSharedAdditions.length} file${externalSharedAdditions.length === 1 ? ' in the system folder has' : 's in the system folder have'} no record of being added through R.A.P.T.O.R.`
          : '',
        scanSummary = `${modeLabel} (${scopeLabel}): ${scanResult.scanned} file${scanResult.scanned === 1 ? '' : 's'} found in ${(scanDurationMs / 1000).toFixed(1)} seconds; ${scanResult.unchanged} unchanged and skipped; ${scanResult.validated} new or changed and checked; ${scanResult.ignored} non-evidence file${scanResult.ignored === 1 ? '' : 's'} ignored.${retentionModeSummary}${reworkSummary}${retentionSummary}${preservationSummary}${promotionSummary}${run.summary()}${encryptedSummary}${externalSummary}`;
      const hasReviewItems = !!(
        candidates.length ||
        archiveCandidates.length ||
        zipCandidates.length ||
        reworkCandidates.length ||
        saarRequestReturns.length ||
        collisionCandidates.length ||
        newUsers.length ||
        disabledStatusUpdates.length ||
        reactivationCandidates.length ||
        unmatched.length ||
        scanResult.rejected.length ||
        contentDuplicates.length ||
        identityConflicts.length ||
        externalSharedAdditions.length
      );
      updateHealth(sourceSystem.id, {lastSync: new Date().toISOString()});
      if (hasReviewItems) {
        pendingSyncBySystem.current.set(sourceSystem.id, review);
        setPendingSync(review);
        const saving = rememberSyncReview(sourceSystem.id, review, baseSystems, baseUsers),
          unsaved = forceFull && (await saving);
        if (unsaved) await showOperationalError(reviewNotSavedMessage, unsaved.error, sourceSystem.id, {audit: false});
        setSyncText('Sync');
        setModal('sync-review');
        const cleanUpCount =
          archiveCandidates.length + zipCandidates.length + reworkCandidates.length + collisionCandidates.length;
        finishProcessing(
          collisionCandidates.length ? 'Scan Complete With Review Items' : 'Scan Complete',
          scanResult.scanned,
          scanResult.scanned,
          `${scanSummary} ${candidates.length} update${candidates.length === 1 ? '' : 's'}, ${newUsers.length} new user${newUsers.length === 1 ? '' : 's'}, and ${cleanUpCount} clean-up action${cleanUpCount === 1 ? '' : 's'} are ready for review${collisionCandidates.length ? `; ${collisionCandidates.length} file${collisionCandidates.length === 1 ? ' shares' : 's share'} a name with an existing file and need${collisionCandidates.length === 1 ? 's' : ''} your decision` : ''}.`,
          'files'
        );
      } else {
        pendingSyncBySystem.current.delete(sourceSystem.id);
        setPendingSync(null);
        setSelected(sourceSystem.id);
        // No changes: leave the database, its checksum, and its backups untouched (field order alone is not a change).
        const recordsChanged =
          (await recordsFingerprint(nextSystems, nextUsers, recognitionAliases, sourceSystem.id, sha256Hex)) !==
          (await recordsFingerprint(baseSystems, baseUsers, recognitionAliases, sourceSystem.id, sha256Hex));
        if (recordsChanged) {
          setSystems(nextSystems);
          setUsers(nextUsers);
          await writeSystemManifest(h, sourceSystem.id, nextSystems, nextUsers);
        }
        await commitSyncRuns(h, Array.from(new Set(syncRunIds)));
        warnAuditFailure(
          await appendAudit(
            `${modeLabel.toUpperCase()}${forceFull ? ' FULL RESCAN' : ''}: scope ${scopeLabel}; no new evidence matches; ${recordsChanged ? 'database saved with refreshed evidence details' : 'no record changes, database and backups not rewritten'}; scanned ${scanResult.scanned} files in ${scanDurationMs} milliseconds; skipped ${scanResult.unchanged} unchanged; validated ${scanResult.validated} new or changed`,
            sourceSystem.id
          )
        );
        setSyncText('Sync');
        finishProcessing(
          'Scan Complete',
          scanResult.scanned,
          scanResult.scanned,
          `${scanSummary} No new users, evidence updates, or clean-up actions were found.`,
          'files'
        );
      }
    } catch (error) {
      if (isSyncCancellation(error)) {
        setSyncText('Sync');
        setProcessing(current =>
          current
            ? {
                ...current,
                phase: 'Sync Stopped by Operator',
                state: 'complete',
                detail: `${ended.stopped}${stopNote}`
              }
            : {title: 'System Sync', phase: 'Sync Stopped by Operator', processed: 0, unit: 'files', state: 'complete'}
        );
      } else if (error instanceof SessionLeaseLostError) {
        setSessionState('blocked');
        setSessionMessage(`${error.message} Reconnect, then restart Sync.`);
        const reported = await showOperationalError(`${ended.paused}${stopNote}`, error, systemId, {
          audit: false,
          fallback: 'Full Access was lost during Sync.'
        });
        updateHealth(systemId, {status: 'error', message: reported.detail});
        setSyncText('Sync');
        failProcessing('Sync Paused — Reconnect Required', reported.message);
      } else {
        const reported = await showOperationalError(`${ended.failed}${stopNote}`, error, systemId);
        updateHealth(systemId, {status: 'error', message: reported.detail});
        setSyncText('Sync');
        failProcessing('Sync Failed', reported.message);
      }
    } finally {
      await run.write(systemId);
      if (isPortableRoot(h)) await portableRequest(h, 'sync-cache-clear', {method: 'POST'}).catch(() => undefined);
      finishLauncherOperation?.();
      syncInProgress.current = false;
      setFullRescanRun(false);
      lastActivity.current = Date.now();
      if (syncAbort.current === controller) syncAbort.current = null;
      setSyncRunning(false);
    }
  }
  async function sync(forceFull = false, organization?: string, syncMode: SyncMode = 'daily') {
    let systemId = effectiveSelected,
      h = rootFor(systemId);
    if (!h) {
      const mapped = await mapFolder(systemId);
      if (!mapped) return;
      h = mapped.handle;
      systemId = mapped.systemId;
    }
    await syncMapped(systemId, h, systems, users, forceFull, organization, syncMode);
  }
  async function openSyncScope() {
    let systemId = effectiveSelected,
      h = rootFor(systemId);
    if (!h) {
      const mapped = await mapFolder(systemId);
      if (!mapped) return;
      h = mapped.handle;
      systemId = mapped.systemId;
    }
    try {
      setSyncOrganizations(
        isPortableRoot(h)
          ? await organizationFolderNames(h)
          : Array.from(new Set(users.filter(user => user.systemId === systemId).map(user => user.organization))).sort()
      );
      setModal(null);
      setSyncScopeOpen(true);
    } catch (error) {
      await showOperationalError('Sync scope could not be loaded.', error, systemId, {
        fallback: 'The organization folder list could not be read.'
      });
    }
  }
  useEffect(() => {
    const startAnotherSync = () => void openSyncScope();
    window.addEventListener('tracker:start-another-sync', startAnotherSync);
    return () => window.removeEventListener('tracker:start-another-sync', startAnotherSync);
  });
  function stopSync() {
    syncAbort.current?.abort();
    setSyncText('Stopping…');
  }
  async function applyVerifiedSync(
    candidateIds: string[],
    reactivationUserIds: string[],
    discoveredUsers: SyncNewUser[],
    archiveIds: string[],
    zipIds: string[],
    reworkIds: string[],
    collisionResolutions: CollisionResolution[]
  ) {
    if (!pendingSync) return;
    if (!syncReviewIsCurrent(pendingSync, saveGenerations.current(pendingSync.systemId))) {
      dropSyncReview(pendingSync.systemId);
      setModal(null);
      notify(staleSyncReviewMessage, 'warning', staleSyncReviewTitle);
      return;
    }
    const matchedDiscoveries = discoveredUsers.filter(item => !!item.matchToUserId),
      newDiscoveries = discoveredUsers.filter(item => !item.matchToUserId),
      approved = new Set(candidateIds),
      approvedReactivations = new Set(reactivationUserIds),
      selectedArchiveIds = new Set(archiveIds),
      automaticZipIds = automaticDatabaseCompressionCandidateIds(
        pendingSync.zipCandidates,
        pendingSync.candidates,
        approved,
        newDiscoveries.map(item => item.record)
      ),
      selectedZipIds = new Set([...zipIds, ...automaticZipIds]),
      selectedReworkIds = new Set(reworkIds),
      collisionChoices = new Map(collisionResolutions.map(item => [item.id, item.keep])),
      selectedCollisions = pendingSync.collisionCandidates.filter(candidate => collisionChoices.has(candidate.id)),
      selectedArchives = distinctByPath(
        pendingSync.archiveCandidates.filter(candidate => selectedArchiveIds.has(candidate.id))
      ),
      selectedZips = distinctByPath(pendingSync.zipCandidates.filter(candidate => selectedZipIds.has(candidate.id))),
      selectedRework = distinctByPath(
        pendingSync.reworkCandidates.filter(candidate => selectedReworkIds.has(candidate.id))
      );
    for (const userId of approvedReactivations) {
      const candidate = pendingSync.reactivationCandidates.find(item => item.userId === userId);
      if (!candidate || !approved.has(candidate.candidateId)) {
        notify('To re-enable this user, also approve the newer active SAAR.', 'warning');
        return;
      }
    }
    if (
      selectedArchives.some(candidate => candidate.requiresCandidateId && !approved.has(candidate.requiresCandidateId))
    ) {
      notify(
        'Approve the newer current file before moving its older duplicates to the organization Archive folder.',
        'warning'
      );
      return;
    }
    const byUser = new Map<string, SyncCandidate[]>();
    for (const candidate of pendingSync.candidates)
      if (approved.has(candidate.id)) {
        const list = byUser.get(candidate.userId);
        if (list) list.push(candidate);
        else byUser.set(candidate.userId, [candidate]);
      }
    for (const [userId, matches] of byUser) {
      const organizations = new Set(
        matches.map(match => match.organization).filter((value): value is string => !!value)
      );
      if (organizations.size > 1) {
        const user = pendingSync.users.find(item => item.id === userId);
        notify(
          `The selected files for ${user?.last}, ${user?.first} name different organizations. Deselect the wrong file, then apply.`,
          'warning',
          'Conflicting Organizations'
        );
        return;
      }
    }
    const requestedActionCount =
        approved.size +
        approvedReactivations.size +
        discoveredUsers.length +
        pendingSync.disabledStatusUpdates.length +
        selectedCollisions.length +
        selectedRework.length +
        selectedZips.length +
        selectedArchives.length,
      actionTotal =
        matchedDiscoveries.length +
        selectedCollisions.length +
        selectedRework.length +
        selectedZips.length +
        selectedArchives.length +
        1;
    let processedActions = 0;
    syncInProgress.current = true;
    lastActivity.current = Date.now();
    setSyncRunning(true);
    let finishLauncherOperation: (() => void) | undefined;
    startProcessing('Apply Sync', 'Preparing Selected Actions', actionTotal, 'actions');
    try {
      setFullRescanRun(pendingSync.fullRescan);
      finishLauncherOperation = await startLauncherProtectedOperation();
      const recorded = recordedQueuedPaths(pendingSync, approved, discoveredUsers, collisionChoices);
      if (!(await queuedMovesStand(outlookRequest(pendingSync.systemId), recorded))) {
        dropSyncReview(pendingSync.systemId);
        setModal(null);
        failProcessing(staleSyncReviewTitle, queuedMoveGoneMessage);
        notify(queuedMoveGoneMessage, 'warning', staleSyncReviewTitle);
        return;
      }
      const queuedRelabels = new Set<string>();
      const matchedResult = await applyConfirmedUserMatches({
          items: matchedDiscoveries,
          users: pendingSync.users,
          approved: [...byUser.values()].flat(),
          reworkPaths: selectedRework.map(candidate => candidate.path),
          emailAccepted: validEmail,
          relabel: (previous, next) => relabelUserArtifacts(pendingSync.handle, previous, next, queuedRelabels),
          onProgress: (item, target) => {
            processedActions++;
            updateProcessing(
              'Matching Users',
              processedActions,
              actionTotal,
              target
                ? `Matched User Record: ${target.last}, ${target.first} · ${target.organization} · ${target.email || 'Official Email Missing'}`
                : item.source,
              'identities'
            );
          }
        }),
        matchedDiscoveryFailures = matchedResult.failures,
        matchedDiscoveryRemaining = matchedResult.remaining,
        matchedEvidenceMoves = matchedResult.moves;
      for (const candidate of matchedResult.candidates) {
        const matches = byUser.get(candidate.userId);
        if (matches) matches.push(candidate);
        else byUser.set(candidate.userId, [candidate]);
      }
      for (const [userId, matches] of byUser) {
        const organizations = new Set(
          matches.map(match => match.organization).filter((value): value is string => !!value)
        );
        if (organizations.size > 1) {
          const user = pendingSync.users.find(item => item.id === userId);
          throw new Error(
            `Conflicting organization tags were selected for ${user?.last}, ${user?.first}. Deselect the incorrect filename before applying.`
          );
        }
      }
      const collisionResolvedIds = new Set<string>(),
        collisionFailures: string[] = [],
        collisionAudits: string[] = [],
        collisionWinners = new Map<string, {kind: string; filename: string; path: string; incoming: boolean}>(),
        collisionEvidenceResults = new Map<string, {filename: string; path: string}>();
      for (const candidate of selectedCollisions) {
        const keep = requiredMapValue(collisionChoices, candidate.id, 'The collision choice');
        try {
          const result = await withStorageMutationTimeout(
            `Resolving collision for ${candidate.incoming.filename}`,
            () => resolveEvidenceCollision(pendingSync.handle, candidate, keep)
          );
          collisionResolvedIds.add(candidate.id);
          collisionEvidenceResults.set(candidate.id, {filename: result.winnerFilename, path: result.winnerPath});
          if (candidate.userId)
            collisionWinners.set(`${candidate.userId}:${candidate.kind}`, {
              kind: candidate.kind,
              filename: result.winnerFilename,
              path: result.winnerPath,
              incoming: keep === 'incoming'
            });
          collisionAudits.push(
            `RESOLVE EVIDENCE COLLISION: ${candidate.classification}; ${candidate.incoming.path} and ${candidate.existing.path}; operator kept ${keep === 'incoming' ? 'incoming' : 'already organized'} file ${result.winnerPath}; other copy archived to ${result.archived}${result.archivedAtCommit ? ' (system folder at Commit)' : ''}; incoming PDF SHA-256 ${candidate.incomingSha256 ?? 'unavailable'}; organized PDF SHA-256 ${candidate.existingSha256 ?? 'unavailable'}`
          );
          if (result.followUpError) collisionFailures.push(`${candidate.incoming.filename}: ${result.followUpError}`);
        } catch (error) {
          if (error instanceof SessionLeaseLostError) throw error;
          const reported = await reportOperationalError(
            `Clean Up could not resolve the duplicate filename for ${candidate.incoming.filename}.`,
            error,
            pendingSync.systemId,
            {fallback: 'Both files are kept for review.'}
          );
          collisionFailures.push(`${candidate.incoming.filename}: ${reported.detail}`);
        } finally {
          processedActions++;
          updateProcessing('Resolving File Collisions', processedActions, actionTotal, candidate.incoming.filename);
        }
      }
      if (collisionAudits.length) warnAuditFailure(await appendAudits(collisionAudits, pendingSync.systemId));
      const reworked: string[] = [],
        reworkedIds = new Set<string>(),
        queuedRework = new Set<string>(),
        reworkFailures: string[] = [];
      await runEvidenceMoveBatches(
        selectedRework,
        batch =>
          withStorageBatchTimeout(`Marking ${batch.length} file${batch.length === 1 ? '' : 's'} REWORK`, signal =>
            reworkEvidenceBatch(pendingSync.handle, batch, signal, queuedRework)
          ),
        async (candidate, outcome) => {
          try {
            if (!outcome.ok) throw outcome.error;
            reworked.push(outcome.value);
            reworkedIds.add(candidate.id);
          } catch (error) {
            if (error instanceof SessionLeaseLostError) throw error;
            const reported = await reportOperationalError(
              `Clean Up could not mark ${candidate.filename} REWORK.`,
              error,
              pendingSync.systemId,
              {fallback: 'Marking the file REWORK failed.'}
            );
            reworkFailures.push(`${candidate.filename}: ${reported.detail}`);
          } finally {
            processedActions++;
            updateProcessing('Marking Correction Files REWORK', processedActions, actionTotal, candidate.filename);
          }
        }
      );
      const compressed: string[] = [],
        compressedIds = new Set<string>(),
        compressionFailures: string[] = [],
        compressionNames = new Map<string, string>(),
        compressionResults = new Map<string, {filename: string; path: string}>();
      await runEvidenceMoveBatches(
        selectedZips,
        batch =>
          withStorageBatchTimeout(`Compressing ${batch.length} PDF${batch.length === 1 ? '' : 's'}`, signal =>
            compressEvidenceBatch(pendingSync.handle, batch, signal)
          ),
        async (candidate, outcome) => {
          try {
            if (!outcome.ok) throw outcome.error;
            const path = outcome.value,
              filename = path.split('/').pop() ?? `${candidate.filename}.zip`;
            compressed.push(path);
            compressedIds.add(candidate.id);
            compressionNames.set(candidate.filename, filename);
            compressionResults.set(scanPathKey(candidate.path), {filename, path});
          } catch (error) {
            if (error instanceof SessionLeaseLostError) throw error;
            const reported = await reportOperationalError(
              `Sync could not automatically compress ${candidate.filename}.`,
              error,
              pendingSync.systemId,
              {fallback: 'Compression failed; the original PDF remains available for review.'}
            );
            compressionFailures.push(`${candidate.filename}: ${reported.detail}`);
          } finally {
            processedActions++;
            updateProcessing('Compressing Verified PDF Evidence', processedActions, actionTotal, candidate.filename);
          }
        }
      );
      const moved: string[] = [],
        archiveFailures: string[] = [],
        archivedIds = new Set<string>(),
        queuedArchives = new Set<string>();
      await runEvidenceMoveBatches(
        selectedArchives,
        batch =>
          withStorageBatchTimeout(`Archiving ${batch.length} file${batch.length === 1 ? '' : 's'}`, signal =>
            archiveEvidenceBatch(pendingSync.handle, batch.map(cleanUpArchiveRequest), signal, false, queuedArchives)
          ),
        async (candidate, outcome) => {
          try {
            if (!outcome.ok) throw outcome.error;
            moved.push(outcome.value);
            archivedIds.add(candidate.id);
          } catch (error) {
            if (error instanceof SessionLeaseLostError) throw error;
            const reported = await reportOperationalError(
              `Clean Up could not archive ${candidate.filename}.`,
              error,
              pendingSync.systemId,
              {fallback: 'Move to the organization Archive folder failed.'}
            );
            archiveFailures.push(`${candidate.filename}: ${reported.detail}`);
          } finally {
            processedActions++;
            updateProcessing(
              'Moving Superseded Evidence to Organization Archive',
              processedActions,
              actionTotal,
              candidate.filename
            );
          }
        }
      );
      const successfulArchives = selectedArchives.filter(candidate => archivedIds.has(candidate.id)),
        successfulRework = selectedRework.filter(candidate => reworkedIds.has(candidate.id)),
        reworkedPathKeys = new Set(successfulRework.map(candidate => scanPathKey(candidate.path))),
        unreworkedPaths = selectedRework
          .filter(candidate => !reworkedIds.has(candidate.id))
          .map(candidate => candidate.path),
        queuedReworkKeys = new Set([...queuedRework].map(scanPathKey)),
        baseUsers = [
          ...pendingSync.users,
          ...newDiscoveries.map(item =>
            approvedNewUserRecord(
              item.record,
              pendingSync.users.map(user => user.organization)
            )
          )
        ].map(user => {
          const removed = user.artifacts.filter(
            artifact => artifact.path && reworkedPathKeys.has(scanPathKey(artifact.path))
          );
          return {
            ...user,
            artifacts: user.artifacts
              .filter(artifact => !artifact.path || !reworkedPathKeys.has(scanPathKey(artifact.path)))
              .map(artifact => ({
                ...artifact,
                ...compressedRecord(artifact, compressionResults, compressionNames)
              })),
            changes: removed.length
              ? [
                  ...(user.changes ?? []),
                  {
                    timestamp: new Date().toISOString(),
                    actor: currentActor(),
                    action: 'Mark Invalid Evidence REWORK',
                    description: reworkHistory(removed, queuedReworkKeys, scanPathKey),
                    rolesBefore: [...user.roles],
                    rolesAfter: [...user.roles],
                    files: removed.map(artifact => artifact.filename)
                  }
                ]
              : user.changes
          };
        }),
        touchedArtifactKeys = new Set<string>();
      matchedResult.older.push(
        ...dropMatchesBehindUnreworked(
          byUser,
          matchedResult.candidates,
          pendingSync.users,
          unreworkedPaths,
          matchedEvidenceMoves,
          matchedResult.unrecorded
        )
      );
      for (const [userId, matches] of byUser)
        for (const match of matches) touchedArtifactKeys.add(`${userId}:${match.kind}`);
      for (const item of newDiscoveries)
        for (const artifact of item.record.artifacts) touchedArtifactKeys.add(`${item.record.id}:${artifact.kind}`);
      for (const user of pendingSync.users)
        for (const artifact of user.artifacts)
          if (compressedRecord(artifact, compressionResults, compressionNames))
            touchedArtifactKeys.add(`${user.id}:${artifact.kind}`);
      for (const key of collisionWinners.keys()) touchedArtifactKeys.add(key);
      const structuralUsers = baseUsers.map(user => {
        const matches = byUser.get(user.id) ?? [],
          replacements = new Map<string, Artifact>(
            matches.map(match => {
              const compressedResult = compressionResults.get(scanPathKey(match.path));
              return [
                match.kind,
                {
                  kind: match.kind,
                  filename: compressedResult?.filename ?? match.filename,
                  path: compressedResult?.path ?? match.path
                }
              ];
            })
          ),
          organization = matches.find(match => match.organization)?.organization ?? user.organization,
          email = matches.find(match => match.email)?.email ?? user.email,
          affiliatedOrganizations =
            matches.find(match => match.affiliatedOrganizations)?.affiliatedOrganizations ??
            derivedAffiliatedOrganizations({...user, organization, email}),
          extractionProvenance = matches.reduce(
            (current, match) =>
              match.extractionProvenance ? mergeExtractionProvenance(current, match.extractionProvenance) : current,
            user.extractionProvenance
          ),
          archivedForUser = successfulArchives.filter(
            candidate => candidate.userId === user.id && candidate.filename !== candidate.currentFilename
          ),
          collisionReplacements = Array.from(collisionWinners.entries()).filter(([key]) =>
            key.startsWith(`${user.id}:`)
          );
        for (const [, winner] of collisionReplacements)
          replacements.set(winner.kind, {kind: winner.kind, filename: winner.filename, path: winner.path});
        const collisionChanges = collisionReplacements.map(([, winner]): ChangeRecord => ({
          timestamp: new Date().toISOString(),
          actor: currentActor(),
          action: 'Resolve evidence filename collision',
          description: `The operator selected ${winner.incoming ? 'the incoming' : 'the already organized'} ${winner.kind} file as authoritative.`,
          rolesBefore: [...user.roles],
          rolesAfter: [...user.roles],
          files: [winner.filename]
        }));
        return {
          ...user,
          organization,
          email,
          affiliatedOrganizations,
          extractionProvenance,
          artifacts: [
            ...user.artifacts.filter(
              artifact =>
                !replacements.has(canonicalArtifactKind(artifact.kind)) &&
                !archivedForUser.some(
                  candidate =>
                    candidate.kind === canonicalArtifactKind(artifact.kind) && candidate.filename === artifact.filename
                )
            ),
            ...replacements.values()
          ],
          changes: [...(user.changes ?? []), ...collisionChanges]
        };
      });
      // A disabled historical user's only SAAR is the file this Sync's Archive preflight moved to the SAAR Archive, which
      // the scan and the location refresh leave out; it is checked at its exact archived path.
      const archivedHistoricalSaars = (
          await Promise.all(
            preflightArchivedSaarArtifacts(pendingSync.preflightDisabledSaars, newDiscoveries).map(
              async ({user, artifact}): Promise<ScannedEvidence[]> => {
                try {
                  const {path, ref} = await artifactEvidenceReference(pendingSync.handle, user, artifact);
                  return [{id: path, path, filename: artifact.filename, ref}];
                } catch {
                  // A file that cannot be opened is left out; Apply then reports that it could not be located.
                  return [];
                }
              }
            )
          )
        ).flat(),
        currentProvenanceEvidence = (items: ScannedEvidence[]) =>
          syncProvenanceEvidence(items, archivedHistoricalSaars, insidePermanentSaarArchive).map(item => ({
            ...item,
            folderOrganization: organizationFromFolderPath(
              item.path,
              pendingSync.handle.name,
              identityFromFilename(item.filename)
            )
          })),
        provenanceTargets = structuralUsers.flatMap(user =>
          user.artifacts
            .filter(artifact => touchedArtifactKeys.has(`${user.id}:${artifact.kind}`))
            .map(artifact => ({user, artifact}))
        );
      let currentEvidence: ScannedEvidence[];
      if (isPortableRoot(pendingSync.handle)) {
        const portableHandle = pendingSync.handle,
          byPath = new Map(pendingSync.evidence.map(item => [scanPathKey(item.path), item])),
          remove = (path: string) => byPath.delete(scanPathKey(path)),
          add = (path: string, filename: string) =>
            byPath.set(scanPathKey(path), {
              id: path,
              path,
              filename,
              ref: {kind: 'portable', systemId: portableHandle.systemId, path, name: filename}
            });
        for (const move of matchedEvidenceMoves) {
          if (move.before.path) remove(move.before.path);
          if (move.after.path) add(move.after.path, move.after.filename);
        }
        for (const candidate of successfulRework) remove(candidate.path);
        for (const candidate of successfulArchives) remove(candidate.path);
        for (const candidate of selectedZips) if (compressedIds.has(candidate.id)) remove(candidate.path);
        for (const result of compressionResults.values()) add(result.path, result.filename);
        for (const candidate of selectedCollisions)
          if (collisionResolvedIds.has(candidate.id)) {
            remove(candidate.incoming.path);
            remove(candidate.existing.path);
            const result = collisionEvidenceResults.get(candidate.id);
            if (result) add(result.path, result.filename);
          }
        currentEvidence = currentProvenanceEvidence(Array.from(byPath.values()));
      } else {
        updateProcessing(
          'Refreshing Current Evidence Locations',
          processedActions,
          actionTotal,
          'Reading file names, locations, sizes, and dates only. PDFs are not reopened.',
          'actions'
        );
        const provenanceLocations = await refreshEvidenceLocations(
          pendingSync.handle,
          undefined,
          undefined,
          pendingSync.organization,
          pendingSync.fullRescan
        );
        currentEvidence = currentProvenanceEvidence(provenanceLocations.evidence);
      }
      const verifyProvenance = (targets: typeof provenanceTargets, phase: string) =>
        verifySyncProvenance(targets, currentEvidence, match => hashEvidenceContainer(match.ref, match.filename), {
          concurrency: 4,
          onCompleted: (completed, total, index) =>
            updateProcessing(phase, completed, total, itemAt(targets, index).artifact.filename, 'files')
        });
      let provenanceResult = await verifyProvenance(provenanceTargets, 'Checking Updated Evidence Files');
      const provenanceVerified = [...provenanceResult.verified];
      if (provenanceResult.failures.length) {
        updateProcessing(
          'Refreshing Stale Evidence References',
          0,
          provenanceResult.failures.length,
          'Refreshing filenames and paths once without reopening unrelated PDF contents.',
          'files'
        );
        const retryLocations = await refreshEvidenceLocations(
          pendingSync.handle,
          undefined,
          undefined,
          pendingSync.organization,
          pendingSync.fullRescan
        );
        currentEvidence = currentProvenanceEvidence(retryLocations.evidence);
        provenanceResult = await verifyProvenance(
          provenanceResult.failures.map(result => result.target),
          'Rechecking Updated Evidence Files'
        );
        provenanceVerified.push(...provenanceResult.verified);
      }
      const provenanceFailures = provenanceResult.failures.map(
          result => `${result.target.artifact.filename}: ${oneLine(result.error)}`
        ),
        failedArtifactKeys = new Set(
          provenanceResult.failures.map(
            result => `${result.target.user.id}:${canonicalArtifactKind(result.target.artifact.kind ?? '')}`
          )
        ),
        discoveredUserIds = new Set(newDiscoveries.map(item => item.record.id)),
        failedNewUserIds = new Set(
          provenanceResult.failures
            .filter(
              result =>
                discoveredUserIds.has(result.target.user.id) &&
                canonicalArtifactKind(result.target.artifact.kind ?? '') === 'SAAR'
            )
            .map(result => result.target.user.id)
        ),
        priorUsersById = new Map(pendingSync.users.map(user => [user.id, user])),
        eligibleStructuralUsers = structuralUsers
          .filter(user => !failedNewUserIds.has(user.id))
          .map(user => {
            const failedKinds = new Set(
              Array.from(failedArtifactKeys)
                .filter(key => key.startsWith(`${user.id}:`))
                .map(key => key.slice(user.id.length + 1))
            );
            if (!failedKinds.size) return user;
            const artifacts = user.artifacts.filter(artifact => !failedKinds.has(canonicalArtifactKind(artifact.kind))),
              prior = priorUsersById.get(user.id);
            if (prior)
              for (const artifact of prior.artifacts)
                if (failedKinds.has(canonicalArtifactKind(artifact.kind))) artifacts.push(artifact);
            return {...user, email: prior && failedKinds.has('SAAR') ? prior.email : user.email, artifacts};
          }),
        verifiedTouchedArtifactKeys = new Set(
          Array.from(touchedArtifactKeys).filter(
            key => !failedArtifactKeys.has(key) && !failedNewUserIds.has(key.slice(0, key.indexOf(':')))
          )
        ),
        successfulReactivationIds = new Set(
          Array.from(approvedReactivations).filter(userId => verifiedTouchedArtifactKeys.has(`${userId}:SAAR`))
        ),
        reactivationById = new Map(pendingSync.reactivationCandidates.map(item => [item.userId, item])),
        reactivationTimestamp = new Date().toISOString(),
        accountUpdatedUsers = eligibleStructuralUsers.map(user => {
          const match = (byUser.get(user.id) ?? []).find(
            candidate =>
              candidate.kind === 'SAAR' && candidate.roles && verifiedTouchedArtifactKeys.has(`${user.id}:SAAR`)
          );
          if (!match?.roles) return user;
          const {roles, privilegedTypes, changed} = saarAccountMetadataUpdate(
            user,
            match.roles,
            match.privilegedTypes ?? []
          );
          if (!changed) return user;
          const change: ChangeRecord = {
            timestamp: reactivationTimestamp,
            actor: currentActor(),
            action: 'Update account role from verified SAAR',
            description: changeDescription(
              `Verified SAAR ${match.filename} changed the account metadata to ${roles.join(', ')}${privilegedTypes.length ? ` (${privilegedTypes.map(type => `_${type}`).join(', ')})` : ''}.`
            ),
            rolesBefore: [...user.roles],
            rolesAfter: roles,
            files: [match.filename]
          };
          return {
            ...user,
            roles,
            privilegedTypes,
            changes: [...(user.changes ?? []), change]
          };
        }),
        statusUpdatedUsers = accountUpdatedUsers.map(user => {
          if (!successfulReactivationIds.has(user.id)) return user;
          const item = reactivationById.get(user.id);
          if (!item) return user;
          const change: ChangeRecord = {
            timestamp: reactivationTimestamp,
            actor: currentActor(),
            action: 'Re-enable user from operator-approved Sync review',
            description: `Operator approved reactivation after verifying active SAAR ${item.filename} dated ${item.activeDate} is newer than disabled SAAR date ${item.disabledDate}.`,
            rolesBefore: [...user.roles],
            rolesAfter: [...user.roles],
            files: [item.filename]
          };
          return {...user, disabled: false, changes: [...(user.changes ?? []), change]};
        }),
        cleanupUpdatedUserIds = new Set([
          ...successfulArchives.map(candidate => candidate.userId),
          ...pendingSync.users
            .filter(user =>
              user.artifacts.some(artifact => artifact.path && reworkedPathKeys.has(scanPathKey(artifact.path)))
            )
            .map(user => user.id),
          ...Array.from(collisionWinners.keys(), key => key.slice(0, key.indexOf(':')))
        ]),
        updatedUserIds = new Set([
          ...Array.from(verifiedTouchedArtifactKeys, value => value.slice(0, value.indexOf(':'))),
          ...pendingSync.disabledStatusUpdates.map(item => item.userId),
          ...successfulReactivationIds,
          ...cleanupUpdatedUserIds
        ]),
        provenanceEvidence = provenanceVerified.map(result => result.evidence),
        nextUsers = applySyncArtifactProvenance(
          statusUpdatedUsers,
          verifiedTouchedArtifactKeys,
          provenanceEvidence,
          reactivationTimestamp,
          currentActor()
        ).map(user => (updatedUserIds.has(user.id) ? clearComplianceNotificationHistory(user) : user)),
        remainingCandidates = retryableSyncCandidates(
          pendingSync.candidates,
          matchedResult.candidates,
          approved,
          failedArtifactKeys
        ),
        remainingReactivationCandidates = pendingSync.reactivationCandidates.filter(
          item => approvedReactivations.has(item.userId) && !successfulReactivationIds.has(item.userId)
        ),
        remainingNewUsers = [
          ...newDiscoveries.filter(item => failedNewUserIds.has(item.record.id)),
          ...matchedDiscoveryRemaining
        ],
        appliedCandidateCount = Math.max(
          0,
          approved.size - remainingCandidates.filter(candidate => !candidate.id.startsWith('identity-match:')).length
        ),
        appliedNewUserCount = Math.max(0, newDiscoveries.length - failedNewUserIds.size),
        appliedExistingMatchCount = successfulMatchedProfileCount(
          matchedResult.candidates,
          verifiedTouchedArtifactKeys
        );
      updateProcessing('Saving Records and Backup', processedActions, actionTotal);
      setSystems(pendingSync.systems);
      setUsers(nextUsers);
      setSelected(pendingSync.systemId);
      // Storage is told of the renamed files that the records leave out only once the records are saved: the rename
      // of a match that an Apply which failed did not record is left for review at Commit.
      await writeSystemManifest(pendingSync.handle, pendingSync.systemId, pendingSync.systems, nextUsers);
      const leftUnrecorded = await leaveMatchesUnrecorded(
        matchedResult.unrecorded,
        queuedRelabels,
        (artifact, target) => leaveRelabelUnrecorded(pendingSync.handle, artifact, target, queuedRelabels)
      );
      matchedDiscoveryFailures.push(...leftUnrecorded.failures);
      let journalFailure = '';
      if (!provenanceFailures.length)
        try {
          await commitSyncRuns(pendingSync.handle, pendingSync.syncRunIds);
        } catch (error) {
          if (error instanceof SessionLeaseLostError) throw error;
          const reported = await reportOperationalError(
            'Sync results were saved, but the Sync run log could not be closed and needs review.',
            error,
            pendingSync.systemId
          );
          journalFailure = reported.detail;
        }
      processedActions++;
      updateProcessing(
        'Preparing Clean Up From the Completed Scan',
        processedActions,
        actionTotal,
        newDiscoveries.length || appliedExistingMatchCount
          ? `${newDiscoveries.length} new user record${newDiscoveries.length === 1 ? '' : 's'} and ${appliedExistingMatchCount} confirmed match${appliedExistingMatchCount === 1 ? '' : 'es'} to existing user records will be checked against the scanned evidence.`
          : undefined
      );
      const failures = [
          ...(journalFailure ? [journalFailure] : []),
          ...matchedDiscoveryFailures,
          ...provenanceFailures,
          ...collisionFailures,
          ...reworkFailures,
          ...compressionFailures,
          ...archiveFailures
        ],
        remainingEvidence = currentEvidence,
        refreshedActiveEvidence = remainingEvidence.filter(
          item =>
            !insideOrganizationRework(item.path) &&
            !insideArchiveTree(item.path) &&
            !insidePermanentSaarArchive(item.path) &&
            evidenceFilenamePassesStorageGate(
              item.filename,
              organizationFromFolderPath(item.path, pendingSync.handle.name, identityFromFilename(item.filename))
            )
        ),
        remainingCollisions = retainUnfinishedCleanup(pendingSync.collisionCandidates, collisionResolvedIds),
        remainingRework = retainUnfinishedCleanup(pendingSync.reworkCandidates, reworkedIds),
        unfinishedArchives = retainUnfinishedCleanup(pendingSync.archiveCandidates, archivedIds)
          .filter(candidate => !candidate.requiresCandidateId || approved.has(candidate.requiresCandidateId))
          .map(candidate => ({...candidate, requiresCandidateId: undefined})),
        detectedArchives = duplicateArchiveCandidates(nextUsers, refreshedActiveEvidence, [], pendingSync.handle.name),
        remainingArchives = distinctByPath([...unfinishedArchives, ...detectedArchives]),
        excludedCleanupPaths = [
          ...remainingArchives.map(candidate => candidate.path),
          ...remainingRework.map(candidate => candidate.path),
          ...remainingCollisions.flatMap(candidate => [candidate.incoming.path, candidate.existing.path])
        ],
        excludedCleanupKeys = new Set(excludedCleanupPaths.map(path => path.replaceAll('\\', '/').toUpperCase())),
        unfinishedZips = retainUnfinishedCleanup(pendingSync.zipCandidates, compressedIds).filter(
          candidate => !excludedCleanupKeys.has(candidate.path.replaceAll('\\', '/').toUpperCase())
        ),
        detectedZips = selectLoosePdfCleanupCandidates(
          refreshedActiveEvidence,
          nextUsers,
          (item, user) =>
            filenameIdentityMatches(item.filename, user) &&
            requiredKinds(user).some(kind => filenameMatchesKind(item.filename, kind)),
          excludedCleanupPaths,
          item => insideActiveOrganizationFolder(item.path, pendingSync.handle.name)
        ).map(item => ({id: `zip:${item.id}`, filename: item.filename, path: item.path, ref: item.ref})),
        remainingZips = distinctByPath([...unfinishedZips, ...detectedZips]),
        remainingCount =
          remainingArchives.length + remainingZips.length + remainingRework.length + remainingCollisions.length,
        remainingUpdateCount = remainingCandidates.length + remainingNewUsers.length,
        remainingReviewCount = remainingCount + remainingUpdateCount,
        continueToCleanup = remainingCount > 0;
      updateHealth(pendingSync.systemId, {lastSync: new Date().toISOString()});
      const missingEmailUsers = newDiscoveries.filter(
        item => !failedNewUserIds.has(item.record.id) && item.missingOfficialEmail && !item.record.email.trim()
      ).length;
      warnAuditFailure(
        await appendAudit(
          `${syncModeLabel(pendingSync.mode).toUpperCase()} APPLY: applied ${appliedCandidateCount} independently verified artifact updates, ${appliedExistingMatchCount} operator-confirmed existing profile matches${queuedRelabels.size ? ` (${queuedRelabels.size} file${queuedRelabels.size === 1 ? '' : 's'} renamed on the system folder at Commit)` : ''}${leftUnrecorded.audit}, and ${appliedNewUserCount} discovered users; ${missingEmailUsers} successfully committed discovered user${missingEmailUsers === 1 ? ' requires' : 's require'} manual Official Email entry; deferred ${remainingUpdateCount} update${remainingUpdateCount === 1 ? '' : 's'} after per-file verification failure; operator approved ${successfulReactivationIds.size} account reactivation${successfulReactivationIds.size === 1 ? '' : 's'} backed by a newer verified active SAAR; resolved ${collisionResolvedIds.size} evidence filename collisions; applied ${pendingSync.disabledStatusUpdates.length} disabled account status update${pendingSync.disabledStatusUpdates.length === 1 ? '' : 's'} from the newest dated SAAR; moved ${reworked.length} correction evidence file${reworked.length === 1 ? '' : 's'} to REWORK filenames in their organization folders${queuedAtCommit(queuedRework.size, reworked.length)}, extracting invalid ZIPs to loose PDFs; compressed ${compressed.length} verified loose PDFs selected by the operator or required for database ingestion and removed their source PDFs after ZIP verification; moved ${moved.length} operator-selected duplicate or superseded files to organization Archive folders${queuedArchives.size ? ` (${queuedArchives.size} committed file${queuedArchives.size === 1 ? '' : 's'} on the system folder at Commit)` : ''}; automatically re-evaluated first-scan evidence after user ingestion; deferred ${remainingCount} cleanup actions; ${pendingSync.unmatched.length} unmatched and ${pendingSync.rejected.length} rejected evidence files; scanned ${pendingSync.scanned} files in ${pendingSync.scanDurationMs} milliseconds`,
          pendingSync.systemId
        )
      );
      const changedVersionAudits = changedVersionAuditLines(
        pendingSync.candidates,
        approved,
        verifiedTouchedArtifactKeys,
        nextUsers,
        canonicalArtifactKind
      );
      if (changedVersionAudits.length) warnAuditFailure(await appendAudits(changedVersionAudits, pendingSync.systemId));
      const remainingSync = remainingReviewCount
          ? {
              ...pendingSync,
              baseSaveGeneration: saveGenerations.current(pendingSync.systemId),
              users: nextUsers,
              evidence: remainingEvidence,
              candidates: remainingCandidates,
              newUsers: remainingNewUsers,
              disabledStatusUpdates: [],
              reactivationCandidates: remainingReactivationCandidates,
              collisionCandidates: remainingCollisions,
              archiveCandidates: remainingArchives,
              zipCandidates: remainingZips,
              reworkCandidates: remainingRework,
              rejected: pendingSync.rejected.filter(item => !item.path || !reworkedIds.has(`rework:${item.path}`))
            }
          : null,
        reopenCleanupReview =
          provenanceFailures.length > 0 ||
          matchedDiscoveryFailures.length > 0 ||
          shouldReopenCleanupReview(
            requestedActionCount,
            cleanupCountThatReopens(remainingCount, remainingRework, selectedReworkIds)
          );
      void rememberSyncReview(pendingSync.systemId, remainingSync, pendingSync.systems, nextUsers);
      if (remainingSync) pendingSyncBySystem.current.set(pendingSync.systemId, remainingSync);
      else pendingSyncBySystem.current.delete(pendingSync.systemId);
      setPendingSync(remainingSync);
      setModal(reopenCleanupReview ? 'sync-review' : null);
      setSyncText('Sync');
      const completedCleanUp = reworked.length + compressed.length + moved.length + collisionResolvedIds.size,
        completionPhase = failures.length
          ? 'Completed With Review Items'
          : continueToCleanup
            ? reopenCleanupReview
              ? 'Sync Complete · Clean Up Ready'
              : 'Review Finished · Clean Up Deferred'
            : 'Sync Complete';
      finishProcessing(
        completionPhase,
        processedActions,
        actionTotal,
        `${appliedCandidateCount} document update${appliedCandidateCount === 1 ? '' : 's'}, ${appliedExistingMatchCount} confirmed user record match${appliedExistingMatchCount === 1 ? '' : 'es'}, ${appliedNewUserCount} new user${appliedNewUserCount === 1 ? '' : 's'}, ${pendingSync.disabledStatusUpdates.length} disabled status update${pendingSync.disabledStatusUpdates.length === 1 ? '' : 's'}, ${successfulReactivationIds.size} user${successfulReactivationIds.size === 1 ? '' : 's'} re-enabled, and ${completedCleanUp} Clean Up action${completedCleanUp === 1 ? '' : 's'} completed.${leftUnrecorded.summary}${remainingUpdateCount ? ` ${remainingUpdateCount} failed evidence update${remainingUpdateCount === 1 ? ' remains' : 's remain'} available for retry without rescanning.` : ''}${continueToCleanup ? ` ${remainingCount} Clean Up action${remainingCount === 1 ? ' is' : 's are'} ready from the main Clean Up button.` : ''}${failures.length ? ` ${failures.length} action${failures.length === 1 ? ' needs' : 's need'} review.` : ''}`
      );
      if (failures.length)
        notify(
          `${appliedCandidateCount} document update(s), ${appliedExistingMatchCount} existing user record match(es), ${appliedNewUserCount} new user(s), ${successfulReactivationIds.size} re-enabled user(s), and ${completedCleanUp} Clean Up action(s) completed. ${failures.length} action(s) need review. The remaining Sync review is still available:\n\n${failures.join('\n')}`,
          'warning',
          'Sync Completed With Review Items'
        );
    } catch (error) {
      const failedSystemId = pendingSync.systemId;
      pendingSyncBySystem.current.set(failedSystemId, pendingSync);
      setPendingSync(pendingSync);
      setSyncText('Sync');
      if (error instanceof SessionLeaseLostError) {
        setSessionState('blocked');
        setSessionMessage(
          'Sync paused because Full Access was lost. Reconnect to resume the review. File actions already completed are kept and will be checked when you reconnect.'
        );
        const reported = await reportOperationalError(
          'Sync paused because Full Access was lost.',
          error,
          failedSystemId,
          {audit: false, fallback: 'Full Access was lost.'}
        );
        setModal(null);
        failProcessing(
          'Sync Paused',
          `${reported.message} Your Sync review was kept. Reconnect to finish the remaining actions.`
        );
        return;
      }
      const reported = await showOperationalError('Sync update failed.', error, failedSystemId, {
        fallback: 'The Sync updates could not be applied.'
      });
      setModal('sync-review');
      failProcessing(
        'Sync Failed',
        `${reported.message} Your Sync review and Clean Up actions were kept. Deselect or fix the failed update, then apply the rest. No rescan is needed.`
      );
    } finally {
      finishLauncherOperation?.();
      syncInProgress.current = false;
      setFullRescanRun(false);
      lastActivity.current = Date.now();
      setSyncRunning(false);
    }
  }
  function resetFilters() {
    setAccountFilter(defaultAccountFilter);
    setEmailFilter('All email statuses');
    setSaarFilter('All SAAR statuses');
    setOrgFilter('All organizations');
    setAffiliationFilter('All affiliated organizations');
    setRoleFilter('All roles');
    setPrivTypeFilter('All privileged user types');
    setStatusFilter('All statuses');
    setArtifactFilter('All artifacts');
    setComplianceFilter(complianceFilterAll);
    setQuery('');
    setDirectoryPageIndex(0);
  }
  /** Brings the User Directory into view and focus once the filter a figure set has rendered. */
  function revealDirectory() {
    requestAnimationFrame(() => {
      const directory = document.getElementById('user-directory');
      directory?.scrollIntoView?.({block: 'start'});
      // Move to the list that just changed, so a keyboard or screen-reader user knows where the result is.
      directory?.focus({preventScroll: true});
    });
  }
  function showCompliance(value: string) {
    resetFilters();
    setComplianceFilter(value);
    revealDirectory();
  }
  /** The In Progress figure lists the users whose account is still being created through an open SAAR request. */
  function showInProgressUsers() {
    resetFilters();
    setAccountFilter('In Progress users');
    revealDirectory();
  }
  /** The Due, Overdue and Missing figures list the users they count (not In Progress users), in every access mode. */
  function showStatus(state: NotificationState) {
    resetFilters();
    setAccountFilter(activeOnlyAccountFilter);
    setStatusFilter(state);
    revealDirectory();
  }
  function changeDirectoryPageSize(value: number) {
    setDirectoryRowsPerPage(directoryPageSize(value));
    setDirectoryPageIndex(0);
  }
  function exportDirectoryCsv() {
    if (!system) return;
    const asOf = new Date(),
      result = filteredDirectoryCsvRows(visible, system, asOf);
    if (!result.rowCount) {
      notify('No users match the selected User Directory filters.', 'info', 'Nothing to Export');
      return;
    }
    const link = document.createElement('a'),
      url = URL.createObjectURL(new Blob([result.csv], {type: 'text/csv;charset=utf-8'}));
    link.href = url;
    link.download = `${safeFilePart(system.name, 80)}_${orgFilter === 'All organizations' ? '' : `${safeFilePart(orgFilter, 60)}_`}Compliance_${calendarDateIn(asOf, complianceTimeZoneFor(system.id)).replaceAll('-', '')}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 0);
    notify(
      `${result.rowCount} user${result.rowCount === 1 ? ' was' : 's were'} exported, one per row. ${result.notCompliant} ${result.notCompliant === 1 ? 'is' : 'are'} not compliant${result.onlyUnderException ? `, ${result.onlyUnderException} of them only under exception` : ''}.`,
      'success',
      'CSV Export Complete'
    );
    void appendAudit(
      `EXPORT FILTERED USER DIRECTORY CSV: system ${system.name}; user status ${accountFilter}; compliance ${complianceFilter}; Official Email ${emailFilter}; SAAR ${saarFilter}; storage organization ${orgFilter}; affiliated organization ${affiliationFilter}; role ${roleFilter}; privileged type ${privTypeFilter}; artifact ${artifactFilter}; status ${statusFilter}; search ${query.trim() ? 'applied' : 'none'}; ${result.rowCount} users; ${result.notCompliant} not compliant; ${result.onlyUnderException} only under exception`,
      system.id
    ).then(warnAuditFailure);
  }
  /**
   * Saves a system's SAAR requests (manifest v11) locally and audits the change. A batch passes deferred: the audit
   * line then goes there, and the batch writes all of its lines with auditSaarBatch. A user change saved with them
   * (manifest v14 In Progress lifecycle) is applied to the latest records in the same local write.
   */
  async function saveSaarRequests(
    systemId: string,
    requests: SaarRequest[],
    audit: string,
    deferred?: string[],
    patch?: SaarUserPatch
  ) {
    const root = rootFor(systemId),
      previous = systems.find(item => item.id === systemId);
    if (!root || !previous) throw new Error('The system folder is not mapped.');
    if (trackerWindow().__activeSystemId !== systemId)
      throw new Error('Select this information system on the main page before changing its SAAR requests.');
    const kept = withinSaarRequestLimit(requests),
      updated: SystemRecord = {...previous};
    if (kept.requests.length) updated.saarRequests = kept.requests;
    else delete updated.saarRequests;
    if (kept.removed)
      audit += `; removed the ${kept.removed} SAAR request${kept.removed === 1 ? '' : 's'} that ended longest ago to stay within ${saarRequestLimit}`;
    const patched = withSaarUserPatch(updated, latestUsers.current, patch),
      nextSystems = systems.map(item => (item.id === systemId ? patched.system : item));
    if (patch?.auditBefore && !(await appendAudit(patch.auditBefore, systemId)))
      throw new Error('The tamper-evident audit log could not record the deletion request. Nothing was changed.');
    await writeSystemManifest(root, systemId, nextSystems, patched.users);
    // The next save in the same batch builds on what was just written, before React renders it.
    latestUsers.current = patched.users;
    setSystems(nextSystems);
    if (patch) setUsers(current => applySaarUserPatch(current, patch));
    if (patch?.remove) {
      setActiveUser(current => (current?.id === patch.remove ? null : current));
      dropSyncReview(systemId);
    }
    // A user deletion's completion line follows the request's own line, in the batch when there is one.
    const lines = [audit, ...(patch?.auditAfter ? [patch.auditAfter] : [])];
    if (deferred) deferred.push(...lines);
    else for (const line of lines) warnAuditFailure(await appendAudit(line, systemId));
  }
  async function auditSaarBatch(systemId: string, lines: string[]) {
    if (lines.length) warnAuditFailure(await appendAudits(lines, systemId));
  }
  /** Saves an edited information system; false when nothing changed, so the caller can say there was nothing to save. */
  async function updateInformationSystem(next: SystemRecord): Promise<boolean> {
    const previous = systems.find(item => item.id === next.id),
      name = oneLine(next.name),
      type = oneLine(next.type),
      organization = oneLine(next.organization);
    if (!previous) throw new Error('The selected information system no longer exists.');
    if (!name || name.length > 200 || !type || type.length > 200 || organization.length > 200)
      throw new Error('System Name and System Type are required and must be 200 characters or fewer.');
    const timeZone = next.timeZone ?? previous.timeZone;
    if (timeZone !== undefined && !isValidTimeZone(timeZone))
      throw new Error('Choose a valid time zone for this information system.');
    const organizationContacts = next.organizationContacts ?? previous.organizationContacts,
      organizationNoticePolicies = next.organizationNoticePolicies ?? previous.organizationNoticePolicies,
      updated: SystemRecord = {
        ...previous,
        name,
        type,
        organization,
        archived: false,
        ...(timeZone !== undefined ? {timeZone} : {}),
        ...(organizationContacts ? {organizationContacts} : {}),
        organizationNoticePolicies
      };
    if (!updated.organizationNoticePolicies?.length) delete updated.organizationNoticePolicies;
    if (systemEditIsUnchanged(previous, updated)) return false;
    const root = rootFor(next.id);
    if (root && trackerWindow().__activeSystemId !== next.id)
      throw new Error(
        'Select this information system on the main page before editing it, so Full Access and the verified backup apply.'
      );
    const nextSystems = systems.map(item => (item.id === updated.id ? updated : item)),
      details = describeSystemEdit(previous, updated);
    if (root) {
      await writeSystemManifest(root, updated.id, nextSystems, users);
      warnAuditFailure(await appendAudit(`EDIT SYSTEM: ${details}`, updated.id));
    }
    setSystems(nextSystems);
    return true;
  }
  // A figure's Due, Overdue or Missing list carries into Contact Users; otherwise it opens on Missing.
  function openContactUsers() {
    setMessagePreset(
      statusFilter === 'Due Within 30 Days' || statusFilter === 'Overdue' || statusFilter === 'Missing'
        ? statusFilter
        : 'Missing'
    );
    setMessageView('individual');
    setModal('messages');
  }
  async function recordNotificationDraft(
    userIds: string[],
    state: NotificationState,
    artifact: string,
    batchNumber: number,
    batchTotal: number,
    issuesById?: ReadonlyMap<string, readonly NotificationIssue[]>
  ) {
    const selectedIds = new Set(userIds),
      timestamp = new Date().toISOString(),
      nextUsers = issuesById
        ? recordBatchIssueNotificationHistory(users, issuesById, timestamp, currentActor(), batchNumber, batchTotal)
        : recordComplianceNotificationHistory(
            users,
            selectedIds,
            state,
            artifact,
            timestamp,
            currentActor(),
            batchNumber,
            batchTotal
          ),
      systemIds = Array.from(new Set(nextUsers.filter(user => selectedIds.has(user.id)).map(user => user.systemId)));
    for (const systemId of systemIds) {
      const root = rootFor(systemId);
      if (!root)
        throw new Error(
          `The system folder for ${systems.find(system => system.id === systemId)?.name ?? systemId} is unavailable.`
        );
      await writeSystemManifest(root, systemId, systems, nextUsers);
    }
    setUsers(nextUsers);
    if (activeUser && selectedIds.has(activeUser.id))
      setActiveUser(nextUsers.find(user => user.id === activeUser.id) ?? activeUser);
  }
  async function prepareOrganizationNoticeDraft(
    systemId: string,
    organization: string,
    entries: OrganizationNoticeEntry[]
  ) {
    const system = systems.find(item => item.id === systemId),
      policy = noticePolicyFor(system?.organizationNoticePolicies ?? [], organization),
      root = rootFor(systemId);
    if (!system || !policy || !root)
      throw new Error(`Map the system folder and record a group email for ${organization} first.`);
    let nextUsers = users;
    const result = await prepareOrganizationNotice(
      {
        system,
        organization: policy.organization,
        groupEmails: policy.groupEmails,
        entries,
        operator: currentActor(),
        generatedAt: new Date(),
        noticeId: newOrganizationNoticeId()
      },
      {
        portable: isPortableRoot(root),
        storeReport: (filename, bytes) => storeComplianceReport(root, filename, bytes),
        audit: action => appendAudit(action, systemId),
        recordHistory: async (userIds, describe) => {
          nextUsers = recordOrganizationNoticeHistory(
            users,
            userIds,
            describe,
            new Date().toISOString(),
            currentActor()
          );
          await writeSystemManifest(root, systemId, systems, nextUsers);
          setUsers(nextUsers);
          if (activeUser && userIds.includes(activeUser.id))
            setActiveUser(nextUsers.find(user => user.id === activeUser.id) ?? activeUser);
        },
        draft: request => organizationServices.draft(systemId, request)
      }
    );
    return {message: result.message, users: nextUsers};
  }
  async function prepareIndividualNotificationDraft(
    user: UserRecord,
    issues: NotificationIssue[],
    ccContactIds: string[] = []
  ) {
    const root = rootFor(user.systemId),
      system = systems.find(item => item.id === user.systemId),
      systemName = system?.name ?? 'Information System',
      cc = individualEmailCc(system?.organizationContacts ?? [], user.organization, ccContactIds, user.email);
    if (noticePolicyFor(system?.organizationNoticePolicies ?? [], user.organization)) {
      const notice = await prepareOrganizationNoticeDraft(user.systemId, user.organization, [{user, issues}]);
      return {user: notice.users.find(item => item.id === user.id) ?? user, message: notice.message};
    }
    if (!root)
      throw new Error(
        `Map the system folder for ${systemName} before preparing this draft so its audit entry and user record history can be saved.`
      );
    if (!validEmail(user.email.trim()))
      throw new Error('Add a valid Official Email to this user record before preparing an Outlook draft.');
    if (!issues.length)
      throw new Error('This user has no missing, due-soon, or overdue requirements to include in a draft.');
    const templateTypes = Array.from(
        new Set(
          issues
            .map(issue => notificationTemplateFor(issue.state, issue.requirement))
            .filter((value): value is Exclude<NotificationTemplate, null> => value !== null)
        )
      ),
      priorDraftCount = (user.changes ?? []).filter(isComplianceNotificationChange).length,
      attemptNumber = priorDraftCount + 1,
      body = individualNotificationBody(issues, attemptNumber),
      subject = outlookDraftSubject(
        'Action Required',
        systemName,
        'Account Documents',
        `Contact Attempt ${attemptNumber}`
      ),
      mailto = `mailto:${encodeURIComponent(user.email.trim())}?subject=${encodeURIComponent(subject)}${cc.emails.length ? `&cc=${encodeURIComponent(cc.emails.join(','))}` : ''}&body=${encodeURIComponent(body)}`,
      templateSummary = templateTypes.length ? templateTypes.join(', ') : 'none';
    if (templateTypes.length && !isPortableRoot(root))
      throw new Error(
        'Attaching Template-folder documents requires the R.A.P.T.O.R. Windows app. Open it and try again.'
      );
    const action = `PREPARE INDIVIDUAL OUTLOOK DRAFT: ${user.last}, ${user.first}; ${user.email}; contact attempt ${attemptNumber}; requirements ${issues.map(issue => `${issue.requirement} (${issue.state})`).join(', ')}; managed templates ${templateSummary}${cc.labels.length ? `; CC ${cc.labels.join(', ')}` : ''}`;
    if (!(await appendAudit(action, user.systemId)))
      throw new Error('The audit entry could not be written, so the Outlook draft was not prepared.');
    const timestamp = new Date().toISOString(),
      nextUsers = recordIndividualComplianceNotificationHistory(users, user.id, issues, timestamp, currentActor());
    await writeSystemManifest(root, user.systemId, systems, nextUsers);
    setUsers(nextUsers);
    if (activeUser?.id === user.id) setActiveUser(nextUsers.find(item => item.id === user.id) ?? user);
    const updatedUser = nextUsers.find(item => item.id === user.id) ?? user;
    if (isPortableRoot(root)) {
      const response = await portableRequest(root, 'outlook-draft', {
          method: 'POST',
          headers: {'Content-Type': 'application/json'},
          body: JSON.stringify({
            to: user.email.trim(),
            ...(cc.emails.length ? {cc: cc.emails.join(';')} : {}),
            subject,
            body,
            templateTypes,
            auditSystemIds: [user.systemId]
          })
        }),
        result = await decodeJsonResponse(response, 'Outlook draft', decodeOperationReceipt);
      return {
        user: updatedUser,
        message: `Outlook draft requested${templateTypes.length ? ` with ${templateTypes.length} applicable template${templateTypes.length === 1 ? '' : 's'} attached` : ''}${result.operationId ? ` · Reference ${result.operationId}` : ''}. It can take a few seconds to appear in Outlook.`
      };
    }
    window.location.assign(mailto);
    return {
      user: updatedUser,
      message:
        'Opening your default email app. Attachments and highlighted filenames require the R.A.P.T.O.R. Windows app.'
    };
  }
  async function saveUser(u: UserRecord, action: string, uploaded: Artifact[] = [], moves: PendingEvidenceMove[] = []) {
    const root = rootFor(u.systemId);
    if (!root) throw new Error('The system folder is not mapped.');
    const previous = users.find(item => item.id === u.id);
    if (previous && previous.email.trim().toLowerCase() !== u.email.trim().toLowerCase()) {
      const emailUpdate = officialEmailUpdate(
        previous.email,
        u.email,
        users.filter(item => item.systemId === u.systemId && item.id !== u.id).map(item => item.email)
      );
      if (!emailUpdate.allowed) throw new Error(emailUpdate.reason);
      u = {...u, email: emailUpdate.email};
    }
    u = clearComplianceNotificationHistory(u);
    const released: {ownerId: string; ownerLabel: string; artifact: Artifact; destination: string}[] = [];
    for (const owner of users.filter(item => item.systemId === u.systemId && item.id !== u.id)) {
      for (const artifact of owner.artifacts) {
        const incoming = uploaded.find(item => evidenceAssociationMatchesTransfer(artifact, item, u));
        if (!incoming) continue;
        let destination = incoming.path ?? '';
        if (!artifact.path || !incoming.path || scanPathKey(artifact.path) !== scanPathKey(incoming.path)) {
          const located = await artifactEvidenceReference(root, owner, artifact);
          moves = [
            ...moves,
            newPendingEvidenceMove('archive-file', owner, currentActor(), {
              file: {
                kind: artifact.kind,
                filename: artifact.filename,
                path: located.path,
                ...(artifact.sha256 ? {sha256: artifact.sha256} : {})
              }
            })
          ];
          destination = `${located.path} (Archive at the next Commit)`;
        }
        released.push({ownerId: owner.id, ownerLabel: `${owner.last}, ${owner.first}`, artifact, destination});
      }
    }
    const releasedByOwner = new Map<string, typeof released>();
    for (const item of released)
      releasedByOwner.set(item.ownerId, [...(releasedByOwner.get(item.ownerId) ?? []), item]);
    const timestamp = new Date().toISOString(),
      targetUser = released.length
        ? {
            ...u,
            changes: [
              ...(u.changes ?? []),
              {
                timestamp,
                actor: currentActor(),
                action: 'Transfer Evidence Association',
                description: changeDescription(
                  `Accepted ${released.length} evidence association${released.length === 1 ? '' : 's'} released from ${Array.from(new Set(released.map(item => item.ownerLabel))).join(', ')}.`
                ),
                rolesBefore: [...u.roles],
                rolesAfter: [...u.roles],
                files: released.map(item => item.artifact.filename)
              }
            ]
          }
        : u,
      nextUsers = users.map(item => {
        if (item.id === u.id) return targetUser;
        const transfers = releasedByOwner.get(item.id);
        if (!transfers?.length) return item;
        const keys = new Set(
            transfers.map(
              transfer =>
                `${canonicalArtifactKind(transfer.artifact.kind)}\u0000${transfer.artifact.filename.toUpperCase()}`
            )
          ),
          artifacts = item.artifacts.filter(
            artifact => !keys.has(`${canonicalArtifactKind(artifact.kind)}\u0000${artifact.filename.toUpperCase()}`)
          ),
          change: ChangeRecord = {
            timestamp,
            actor: currentActor(),
            action: 'Release Evidence Association',
            description: `Transferred ${transfers.length} evidence association${transfers.length === 1 ? '' : 's'} to ${u.last}, ${u.first}.`,
            rolesBefore: [...item.roles],
            rolesAfter: [...item.roles],
            files: transfers.map(transfer => transfer.artifact.filename)
          };
        return clearComplianceNotificationHistory({...item, artifacts, changes: [...(item.changes ?? []), change]});
      }),
      nextSystems = systems.map(item =>
        item.id === u.systemId
          ? withPendingMoves(
              item,
              updatePendingEvidenceQueue(item.pendingEvidenceMoves, moves, [
                {userId: u.id, work: u.disabled ? 'restore-saar' : 'archive-user'}
              ])
            )
          : item
      );
    await writeSystemManifest(root, u.systemId, nextSystems, nextUsers);
    setSystems(nextSystems);
    setUsers(nextUsers);
    setActiveUser(targetUser);
    const transferSummary = released.length
      ? `; transferred ${released.length} evidence association${released.length === 1 ? '' : 's'} from ${Array.from(new Set(released.map(item => item.ownerLabel))).join(', ')}; prior locations ${released.map(item => item.destination).join(', ')}`
      : '';
    warnAuditFailure(await appendAudit(`${action}${transferSummary}`, u.systemId));
  }
  async function editUserInformation(
    previous: UserRecord,
    input: Pick<UserRecord, 'last' | 'first' | 'middle' | 'email' | 'organization' | 'affiliatedOrganizations'>
  ) {
    const root = rootFor(previous.systemId);
    if (!root) throw new Error('Map this system before editing user information.');
    await requireActiveLease(root);
    const last = oneLine(input.last),
      first = oneLine(input.first),
      middle = oneLine(input.middle).slice(0, 10),
      organization = oneLine(input.organization),
      affiliatedOrganizations = normalizeAffiliatedOrganizations(input.affiliatedOrganizations),
      emailResult = officialEmailUpdate(
        previous.email,
        input.email,
        users.filter(item => item.systemId === previous.systemId && item.id !== previous.id).map(item => item.email)
      );
    if (!last || last.length > 100 || !first || first.length > 100)
      throw new InputError('First and Last Name are required and limited to 100 characters.');
    if (middle.length > 20) throw new InputError('Middle Initial is limited to 20 characters.');
    if (!validOrganizationFolderName(organization))
      throw new InputError('Select or enter a valid Organization. It is also used as the organization folder name.');
    if (!emailResult.allowed) throw new InputError(emailResult.reason);
    const identityChanged =
      identityKey(previous.last, previous.first) !== identityKey(last, first) ||
      previous.organization.trim().toUpperCase() !== organization.toUpperCase();
    if (previous.disabled && identityChanged)
      throw new InputError(
        'Re-enable a disabled user before changing the name or Organization. Official Email, Middle Initial, and affiliations can still be corrected.'
      );
    if (
      isInProgressUser(previous) &&
      (identityChanged || previous.middle !== middle || previous.email !== emailResult.email)
    )
      throw new InputError(inProgressIdentityLocked);
    const conflictSummary = userInformationEditConflicts(
      previous,
      {last, first, organization, email: emailResult.email},
      users
    ).messages.join(' ');
    const affiliationsChanged = previous.affiliatedOrganizations.join('\0') !== affiliatedOrganizations.join('\0'),
      changed =
        previous.last !== last ||
        previous.first !== first ||
        previous.middle !== middle ||
        previous.organization !== organization ||
        previous.email !== emailResult.email ||
        affiliationsChanged;
    if (!changed) return previous;
    syncInProgress.current = true;
    lastActivity.current = Date.now();
    let finishLauncherOperation: (() => void) | undefined;
    try {
      finishLauncherOperation = await startLauncherProtectedOperation();
      const extractionProvenance = operatorProvenance(previous.extractionProvenance, {
          identity:
            previous.last !== last || previous.first !== first || previous.middle !== middle
              ? 'Name or Middle Initial edited by the operator.'
              : '',
          organization: previous.organization !== organization ? 'Organization edited by the operator.' : '',
          officialEmail: previous.email !== emailResult.email ? 'Official Email edited by the operator.' : ''
        }),
        details = [
          previous.last !== last || previous.first !== first
            ? `name ${previous.last}, ${previous.first} to ${last}, ${first}`
            : '',
          previous.middle !== middle ? `Middle Initial ${previous.middle || 'blank'} to ${middle || 'blank'}` : '',
          previous.organization !== organization ? `organization ${previous.organization} to ${organization}` : '',
          affiliationsChanged
            ? `affiliated organizations ${formatAffiliatedOrganizations(previous.affiliatedOrganizations) || 'none'} to ${formatAffiliatedOrganizations(affiliatedOrganizations) || 'none'}`
            : '',
          previous.email !== emailResult.email
            ? `Official Email ${previous.email || 'blank'} to ${emailResult.email || 'blank'}`
            : ''
        ].filter(Boolean),
        record: ChangeRecord = {
          timestamp: new Date().toISOString(),
          actor: currentActor(),
          action: 'Edit User Information',
          description: changeDescription(
            [...details, identityChanged ? 'Evidence files are renamed at the next Commit.' : '']
              .filter(Boolean)
              .join('; ')
          ),
          rolesBefore: [...previous.roles],
          rolesAfter: [...previous.roles],
          files: []
        },
        savedRecord = clearComplianceNotificationHistory({
          ...previous,
          last,
          first,
          middle,
          organization,
          affiliatedOrganizations,
          email: emailResult.email,
          extractionProvenance,
          artifacts: previous.artifacts,
          changes: [...(previous.changes ?? []), record]
        });
      if (conflictSummary) {
        details.push(`duplicate review required: ${conflictSummary}`);
        savedRecord.changes?.push({
          timestamp: new Date().toISOString(),
          actor: currentActor(),
          action: 'Flag Possible Duplicate After User Edit',
          description: changeDescription(conflictSummary),
          rolesBefore: [...previous.roles],
          rolesAfter: [...previous.roles],
          files: []
        });
      }
      await saveUser(
        savedRecord,
        `EDIT USER INFORMATION: ${previous.last}, ${previous.first}; ${details.join('; ')}${identityChanged ? '; evidence files queued for renaming at the next Session Commit' : ''}`,
        [],
        identityChanged ? [newPendingEvidenceMove('relabel-user', savedRecord, currentActor())] : []
      );
      dropSyncReview(previous.systemId);
      const notice = userInformationEditNotice(0, '', conflictSummary, identityChanged);
      notify(notice.message, notice.tone, notice.title);
      return savedRecord;
    } finally {
      finishLauncherOperation?.();
      syncInProgress.current = false;
      lastActivity.current = Date.now();
    }
  }
  async function deleteUserRecord(user: UserRecord, justification: string) {
    const root = rootFor(user.systemId),
      refusal = inProgressDeleteRefusal(user, systems.find(item => item.id === user.systemId)?.saarRequests ?? []);
    if (!root) throw new Error('The system folder is not mapped.');
    if (refusal) throw new Error(refusal);
    const move = deletedUserMove(user, currentActor()),
      nextUsers = users.filter(item => item.id !== user.id),
      nextSystems = systems.map(item =>
        item.id === user.systemId
          ? withPendingMoves(item, updatePendingEvidenceQueue(item.pendingEvidenceMoves, [move]))
          : item
      );
    await writeSystemManifest(root, user.systemId, nextSystems, nextUsers);
    setSystems(nextSystems);
    setUsers(nextUsers);
    setActiveUser(null);
    dropSyncReview(user.systemId);
    setModal(null);
    warnAuditFailure(
      await appendAudit(
        formatDeleteUserCompletionAudit({
          last: user.last,
          first: user.first,
          justification,
          moved: [],
          missingErrors: [],
          queued: user.artifacts.length
        }),
        user.systemId
      )
    );
  }
  async function openEvidenceLocation(user: UserRecord, artifact: Artifact) {
    const root = rootFor(user.systemId);
    if (!root) {
      notify('Map the system folder before opening the evidence location.', 'warning');
      return;
    }
    if (!isPortableRoot(root)) {
      notify(
        'Open the R.A.P.T.O.R. Windows app to locate evidence in File Explorer. The browser cannot open Windows folders.',
        'warning',
        'File Explorer Unavailable'
      );
      return;
    }
    const open = async (path: string) =>
      portableRequest(root, `file-location?path=${encodeURIComponent(path)}`, {method: 'POST'});
    try {
      let path =
        artifact.path ||
        `Organizations/${safeFilePart(user.organization)}/${safeFilePart(user.last)}_${safeFilePart(user.first)}/${artifact.filename}`;
      try {
        await open(path);
        return;
      } catch {
        const locations = await refreshEvidenceLocations(root),
          match = locations.evidence.find(
            item =>
              item.filename.toUpperCase() === artifact.filename.toUpperCase() &&
              filenameIdentityMatches(item.filename, user)
          );
        if (!match)
          throw new Error(
            'The referenced evidence file was not found in the active evidence folders. Run Reconciliation for details.'
          );
        path = match.path;
        await open(path);
      }
    } catch (error) {
      await showOperationalError(
        `Evidence location could not be opened for ${artifact.filename}.`,
        error,
        user.systemId,
        {fallback: 'The evidence file could not be located in Windows File Explorer.'}
      );
    }
  }
  async function openReconciliation() {
    const root = rootFor(effectiveSelected);
    if (!root) {
      notify(
        `Map ${system ? `the system folder for ${system.name}` : 'the selected system folder'} before running Reconciliation. Its documents are kept in that folder.`,
        'warning',
        'Reconciliation Unavailable'
      );
      return;
    }
    setReconciliationIssues([]);
    setReconciliationError('');
    setReconciliationReportStatus('');
    setReconciliationSavedAt('');
    setReconciliationLoading(true);
    setModal('reconciliation');
    startProcessing('Reconciliation', 'Locating Recorded Evidence', undefined, 'files');
    try {
      const result = await locateEvidenceForCheck(root, (processed, total) =>
          updateProcessing('Locating Recorded Evidence', processed, total, undefined, 'files')
        ),
        systemRecords = users.filter(user => user.systemId === effectiveSelected),
        recordedEvidence = result.evidence.filter(item => reconciliationIncludesEvidence(systemRecords, item)),
        recordedRejected = result.rejected.filter(item => reconciliationIncludesEvidence(systemRecords, item)),
        hashedNames = new Set(
          systemRecords.flatMap(user =>
            user.artifacts.filter(artifact => !!artifact.sha256).map(artifact => artifact.filename.toUpperCase())
          )
        ),
        hashTargets = recordedEvidence.filter(item => hashedNames.has(item.filename.toUpperCase())),
        hashResults = await mapWithConcurrency(
          hashTargets,
          4,
          async item => {
            try {
              return {item, sha256: await hashEvidenceContainer(item.ref, item.filename)};
            } catch (error) {
              return {
                item,
                error: errorDetail(error, 'This evidence file could not be checked within the safety limit.')
              };
            }
          },
          {
            onCompleted: (completed, total, index) =>
              updateProcessing(
                'Hashing Recorded Evidence',
                completed,
                total,
                itemAt(hashTargets, index).filename,
                'files'
              )
          }
        ),
        hashes = new Map(
          hashResults.flatMap((result): [string, string][] =>
            result.sha256 === undefined ? [] : [[scanPathKey(result.item.path), result.sha256]]
          )
        ),
        hashFailures: ScanRejection[] = hashResults
          .filter(result => 'error' in result)
          .map(result => ({
            filename: result.item.filename,
            path: result.item.path,
            ref: result.item.ref,
            reason: result.error ?? 'This evidence file could not be checked within the safety limit.'
          })),
        evidenceWithHashes = recordedEvidence.map(item => {
          const base = {
              filename: item.filename,
              path: item.path,
              folderOrganization: organizationFromFolderPath(item.path, root.name)
            },
            sha256 = hashes.get(scanPathKey(item.path));
          return sha256 ? {...base, sha256} : base;
        }),
        issues = [
          ...reconcileEvidence(systemRecords, evidenceWithHashes, [...recordedRejected, ...hashFailures]),
          ...possibleDuplicateUserIssues(systemRecords)
        ],
        ignoredCount =
          result.evidence.length - recordedEvidence.length + result.rejected.length - recordedRejected.length;
      setReconciliationIssues(issues);
      const request = outlookRequest(effectiveSelected);
      if (request) {
        const saved = savedReconciliation(effectiveSelected, issues, result.scanned, currentActor());
        void saveLastResult(request, saved)
          .then(() => setLastResults(current => current && {...current, reconciliation: saved}))
          .catch(() => undefined);
      }
      finishProcessing(
        hashFailures.length ? 'Reconciliation Complete With Read Errors' : 'Reconciliation Complete',
        result.scanned,
        result.scanned,
        `${issues.length} review item${issues.length === 1 ? '' : 's'} found; ${ignoredCount} excluded item${ignoredCount === 1 ? ' was' : 's were'} ignored; ${hashFailures.length} read error${hashFailures.length === 1 ? ' was' : 's were'} listed.`,
        'files'
      );
    } catch (error) {
      const reported = await reportOperationalError('Reconciliation failed.', error, effectiveSelected, {
        fallback: 'Reconciliation could not be completed.'
      });
      setReconciliationError(reported.message);
      failProcessing('Reconciliation Failed', reported.message);
    } finally {
      setReconciliationLoading(false);
    }
  }
  async function generateReconciliationReport() {
    const selectedSystem = system,
      root = rootFor(effectiveSelected);
    if (!selectedSystem || !root || reconciliationLoading || reconciliationError) return;
    setReconciliationReportGenerating(true);
    setReconciliationReportStatus('');
    startProcessing('Reconciliation Report', 'Generating PDF', 0, 3, 'steps');
    try {
      const generatedAtUtc = new Date().toISOString(),
        reportId = `REC-${generatedAtUtc.replace(/[-:.TZ]/g, '').slice(0, 14)}-${crypto.randomUUID().slice(0, 8).toUpperCase()}`,
        filename = `Reconciliation-Report_${safeFilePart(selectedSystem.name, 60)}_${reportId}.pdf`,
        {createReconciliationReportPdf} = await import('./reconciliation-report'),
        bytes = await createReconciliationReportPdf({
          reportId,
          generatedAtUtc,
          operator: currentActor(),
          applicationVersion,
          ruleSetVersion: complianceRuleSetVersion,
          informationSystem: selectedSystem.name,
          mappedFolder: root.name,
          issues: reconciliationIssues
        });
      updateProcessing('Storing Verified Report', 1, 3, filename, 'steps');
      const stored = await storeComplianceReport(root, filename, bytes);
      if (
        !(await appendAudit(
          `GENERATE RECONCILIATION REPORT: report ${reportId}; file ${stored.filename}; SHA-256 ${stored.sha256}; ${reconciliationIssues.length} findings`,
          selectedSystem.id
        ))
      )
        throw new Error('The report was stored, but its audit entry could not be written.');
      updateProcessing('Downloading Report', 2, 3, filename, 'steps');
      const copy = new Uint8Array(bytes.byteLength);
      copy.set(bytes);
      const link = document.createElement('a'),
        url = URL.createObjectURL(new Blob([copy], {type: 'application/pdf'}));
      link.href = url;
      link.download = filename;
      document.body.appendChild(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 0);
      setReconciliationReportStatus(`${filename} saved and downloaded. SHA-256: ${stored.sha256}`);
      finishProcessing('Reconciliation Report Complete', 3, 3, filename, 'steps');
    } catch (error) {
      const reported = await showOperationalError(
        'Reconciliation report generation failed.',
        error,
        effectiveSelected,
        {fallback: 'The reconciliation report could not be generated, stored, or downloaded.'}
      );
      setReconciliationReportStatus(reported.message);
      failProcessing('Reconciliation Report Failed', reported.message);
    } finally {
      setReconciliationReportGenerating(false);
    }
  }
  async function openLocalWorkspace() {
    const root = rootFor(effectiveSelected);
    if (!root || !isPortableRoot(root)) return;
    try {
      await portableRequest(root, 'workspace-open', {method: 'POST'});
    } catch (error) {
      await showOperationalError('The local copy could not be opened.', error, effectiveSelected, {
        fallback: 'The local copy folder could not be opened in File Explorer.'
      });
    }
  }
  async function commitSession() {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (!root || sessionState !== 'active' || accessMode !== 'full') return;
    if (syncInProgress.current) return;
    syncInProgress.current = true;
    lastActivity.current = Date.now();
    let finishLauncherOperation: (() => void) | undefined;
    setSessionChangeSummary(current => ({
      ...current,
      state: 'committing',
      message: 'Committing your changes to the system folder and checking the result…'
    }));
    startProcessing('Commit Session', 'Checking Local Changes', 0, 1, 'checks');
    try {
      finishLauncherOperation = await startLauncherProtectedOperation();
      // Set once the launcher's background job took the Commit; that job writes the COMMIT audit line itself.
      const handOff = {started: false};
      const result = await publishSystemWorkspace(
          root,
          systemId,
          systems,
          users,
          undefined,
          (phase, detail, processed = 0, total, unit) =>
            updateProcessing(
              phase,
              processed,
              total,
              detail,
              unit ?? (phase === 'Checking Local Changes' ? 'checks' : 'files')
            ),
          {
            keepSession: true,
            onHandedOff: () => {
              handOff.started = true;
            }
          }
        ),
        moveWarnings = result.moveWarnings ?? [],
        details = [...moveWarnings, ...(result.completionErrors ?? [])].slice(0, 3).join(' | '),
        reportFiles = (result.publishedReports ?? 0) + (result.publishedErrorReports ?? 0),
        reportNote = reportFiles
          ? ` ${reportFiles} waiting report file${reportFiles === 1 ? ' was' : 's were'} copied to the system folder.`
          : '';
      const heldNote = heldMovesNote(result.heldMoves);
      // Foreground only: the background job wrote its own COMMIT line, with the same counts and "job <id>".
      if (!result.noChanges && !handOff.started)
        warnAuditFailure(
          await appendAudit(
            `COMMIT LOCAL WORKSPACE: ${result.evidenceFastPath ? 'database-only change; no evidence processing required' : `published ${result.publishedFiles ?? 0} verified evidence files; moved ${result.completedFiles ?? 0} local copies to the organization Complete folder`}; published ${result.publishedReports ?? 0} reports and ${result.publishedErrorReports ?? 0} error-report files; ${result.completionErrors?.length ?? 0} publication warnings${details ? `; ${details}` : ''}`,
            systemId
          )
        );
      const warningCount = moveWarnings.length + (result.completionErrors?.length ?? 0),
        warning = warningCount
          ? ` ${warningCount} warning${warningCount === 1 ? ' needs' : 's need'} review: ${details}`
          : '';
      if (result.noChanges) {
        setSessionChangeSummary({
          state: 'clean',
          databaseChangePending: false,
          pendingEvidenceCount: 0,
          lastCommittedAt: result.saved
        });
        finishProcessing(
          'No Pending Changes',
          1,
          1,
          'There were no changes to commit. The system folder was not opened.',
          'checks'
        );
        return;
      }
      setSessionChangeSummary({
        state: 'clean',
        databaseChangePending: false,
        pendingEvidenceCount: 0,
        lastCommittedAt: result.saved
      });
      finishProcessing(
        'Commit Complete',
        result.evidenceFastPath ? 1 : (result.publishedFiles ?? 0),
        result.evidenceFastPath ? 1 : (result.publishedFiles ?? 0),
        result.evidenceFastPath
          ? `${result.unchanged && reportFiles ? 'The records in the system folder were already up to date.' : 'The records were updated in the system folder.'} No evidence files had changed.${reportNote}${heldNote}${warning}`
          : `The records and evidence in the system folder are up to date.${reportNote}${heldNote}${warning}`,
        result.evidenceFastPath ? 'changes' : 'files'
      );
    } catch (error) {
      const reported = await showOperationalError(
        error instanceof CommitJobUnreachableError ? 'The Commit Session result is unknown.' : 'Commit Session failed.',
        error,
        systemId,
        {
          fallback: 'Your changes are kept in the local copy. Select Commit Session again to retry.'
        }
      );
      setSessionChangeSummary({state: 'attention', message: reported.detail});
      failProcessing('Commit Failed', reported.message);
    } finally {
      finishLauncherOperation?.();
      syncInProgress.current = false;
      lastActivity.current = Date.now();
    }
  }
  async function logOff() {
    const systemId = trackerWindow().__activeSystemId,
      root = rootFor(systemId);
    /* with no folder mapped there is nothing to publish or release, so Log Off just closes the app */ if (
      sessionState !== 'active' &&
      sessionState !== 'unmapped'
    )
      return;
    shutdownStarted.current = true;
    syncAbort.current?.abort();
    if (trackerWindow().__portableHost) {
      const request = await portableFetch(
        fetch,
        '/api/logoff',
        'operator logoff',
        {method: 'POST', credentials: 'same-origin', cache: 'no-store', headers: launcherHeaders()},
        false,
        0,
        10000
      );
      if (!request.ok) {
        shutdownStarted.current = false;
        setSessionMessage('R.A.P.T.O.R. could not start Log Off.');
        setSessionState('blocked');
        return;
      }
      setSessionMessage(
        accessMode === 'full' && root
          ? 'Log Off started. Keep this window open until it says Log Off is complete. If you close it sooner, anything not yet published stays in the local copy on this computer for the next Full Access session.'
          : 'Log Off started. You may close this window; R.A.P.T.O.R. will finish closing in the system tray.'
      );
      setSessionState('logged-off');
      setModal(null);
    }
    let finalPublicationComplete = true,
      logOffWarnings = 0;
    // Background Commit: the request Log Off passes and the audit lines around it (log-off-commit.ts).
    const logOffAudit = async (line: string) => warnAuditFailure(await appendAudit(line, systemId)),
      {handOff, request: logOffRequest} = logOffCommitRequest(logOffAudit, () =>
        setSessionMessage(
          'Log Off: R.A.P.T.O.R. is publishing your changes in the background. You may close this window; publishing continues from the system tray, and R.A.P.T.O.R. closes when it finishes.'
        )
      );
    try {
      if (root && systemId) {
        if (accessMode === 'read-only')
          warnAuditFailure(await appendAudit('READ-ONLY SESSION END: operator logoff', systemId));
        else {
          const publication = await publishForShutdown(root, systemId, logOffRequest);
          logOffWarnings = publication.warningCount;
          await finishLogOffCommit(handOff, publication, logOffAudit, () => releaseLeaseForShutdown(root));
        }
      }
    } catch (error) {
      finalPublicationComplete = false;
      await failLogOffCommit(handOff, error, logOffAudit);
      if (!handOff.unreachable) {
        void reportOperationalError(
          'The Commit at Log Off failed. Your changes are kept in the local copy.',
          error,
          systemId
        );
        if (accessMode === 'full') await launcherPost('/api/backup-failed', true);
      }
    } finally {
      setSessionMessage(
        trackerWindow().__portableHost
          ? finalPublicationComplete
            ? `Log Off is complete.${logOffWarnings ? ` ${logOffWarnings} Commit warning${logOffWarnings === 1 ? ' was' : 's were'} written to the audit log for review.` : ''} R.A.P.T.O.R. is closing.`
            : handOff.unreachable
              ? 'Log Off is complete in this window. R.A.P.T.O.R. stopped answering after it took the Commit, so open R.A.P.T.O.R. again to check whether it finished. Your changes are kept in the local copy until it does.'
              : handOff.started && !handOff.failed
                ? 'Log Off is complete in this window. R.A.P.T.O.R. keeps publishing your changes from the system tray and closes when it finishes.'
                : 'The Commit at Log Off was not confirmed. Your changes are kept in the local copy.'
          : `You are logged off. The ${accessMode === 'read-only' ? 'Read-Only' : 'Full Access'} session has ended.`
      );
      setSessionState('logged-off');
      setModal(null);
      await launcherPost('/api/shutdown-ready', true);
    }
  }
  async function endBlockedSession() {
    const systemId = trackerWindow().__activeSystemId,
      root = rootFor(systemId);
    shutdownStarted.current = true;
    syncAbort.current?.abort();
    if (systemId)
      void reportOperationalError(
        'Operator ended a blocked session without committing more changes.',
        new Error('The local copy was kept so the next Full Access session can resume safely.'),
        systemId,
        {audit: false}
      );
    if (root && accessMode === 'full')
      try {
        await releaseLeaseForShutdown(root);
      } catch {
        /* The short lease expiry remains the recovery fallback. */
      }
    if (accessMode === 'full') await launcherPost('/api/backup-failed', true);
    if (trackerWindow().__portableHost) await launcherPost('/api/logoff', true);
    setSessionMessage(
      trackerWindow().__portableHost
        ? 'The blocked session is closing. Your changes are kept in the local copy.'
        : 'The blocked session ended without committing more changes.'
    );
    setSessionState('logged-off');
    setModal(null);
    await launcherPost('/api/shutdown-ready', true);
  }
  async function reconnect() {
    const systemId = trackerWindow().__activeSystemId,
      root = rootFor(systemId);
    if (!systemId || !root) {
      setSessionState('unmapped');
      return;
    }
    try {
      if (accessMode === 'full') {
        const lease = await acquireLease(root, sessionId);
        if (!lease.acquired) throw new SessionLeaseLostError(leaseHolderMessage(lease));
        try {
          updateHealth(systemId, {status: 'checking', message: 'Checking the records, backup and audit log…'});
          const verification = await verifyMappedStorageHealth(root, systemId, true, true);
          if (verification.manifest) await applyVerifiedSystemManifest(systemId, verification.manifest);
          recordVerificationRecovery(systemId, verification);
          updateHealth(systemId, {
            status: 'healthy',
            lastSaved: verification.saved,
            lastBackup: verification.backup,
            message: `Records, backup ${verification.filename} and ${verification.auditEntries} audit-log entries checked on reconnect.${verification.checksumInitialized ? ' First check recorded for these older records.' : ''}${verification.backupRecoveryWarning ? ` ${verification.backupRecoveryWarning}` : ''}`
          });
        } catch (error) {
          await releaseLease(root, sessionId);
          const reported = await reportOperationalError('Reconnection storage verification failed.', error, systemId, {
            audit: false
          });
          await activateReadOnlyRecovery(
            systemId,
            'Reconnection storage verification failed.',
            error,
            `Full Access was not reopened because the reconnect check failed. Read-Only Access remains available. ${reported.message}`,
            reported.detail
          );
          return;
        }
      } else {
        const shared = await readManifestAfterStorageSettles(root);
        if (shared) await applyVerifiedSystemManifest(systemId, shared);
      }
      lastActivity.current = Date.now();
      setSessionState('active');
      setSessionMessage('');
      warnAuditFailure(
        await appendAudit(`${accessMode === 'read-only' ? 'READ-ONLY' : 'FULL ACCESS'} SESSION RECONNECTED`, systemId)
      );
    } catch (error) {
      const reported = await reportOperationalError('Session reconnection failed.', error, systemId, {audit: false});
      setSessionMessage(
        error instanceof PortableStorageBusyError
          ? 'The previous system folder task is still finishing. Wait a moment, then select Try to Reconnect again.'
          : reported.message
      );
      setSessionState('blocked');
    }
  }
  async function openRestore() {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (!root) {
      notify(
        `Map ${system ? `the system folder for ${system.name}` : 'the selected system folder'} before restoring a backup. Backups are kept in that folder.`,
        'warning',
        'Restore Unavailable'
      );
      return;
    }
    setRestoreCandidates([]);
    setRestoreDrill(null);
    setRestoreLoading(true);
    setModal('restore');
    try {
      if (isPortableRoot(root)) {
        const response = await portableRequest(root, `backups?logical=${encodeURIComponent(systemId)}`);
        setRestoreCandidates(await decodeJsonResponse(response, 'Backup listing', decodeRestoreCandidates));
      } else setRestoreCandidates(await listRestoreCandidates(root, systemId));
    } catch (error) {
      await showOperationalError('Backup listing failed.', error, systemId, {
        fallback: 'Unable to read the backup folder.'
      });
      setModal(null);
    } finally {
      setRestoreLoading(false);
    }
  }
  async function runRestoreDrill(filename: string) {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (!root) return;
    setRestoreDrill(null);
    setRestoreDrillLoading(true);
    try {
      let result: RestoreDrillResult;
      if (isPortableRoot(root)) {
        const response = await portableRequest(
          root,
          `restore-drill?logical=${encodeURIComponent(systemId)}&file=${encodeURIComponent(filename)}`,
          {method: 'POST'}
        );
        result = await decodeJsonResponse(response, 'Restore drill', decodeRestoreDrillResponse);
      } else {
        const verified = await readVerifiedBackup(root, filename, systemId),
          roundTrip = decodeTrackerManifest(JSON.parse(JSON.stringify(verified.data))),
          roundTripSystem = roundTrip?.systems[0];
        if (!roundTrip || roundTrip.systems.length !== 1 || roundTripSystem?.id !== systemId)
          throw new Error('The backup records could not be reconstructed in memory.');
        result = {
          healthy: true,
          filename,
          created: verified.created,
          systemName: roundTripSystem.name,
          userCount: roundTrip.users.length,
          contentHash: verified.contentHash,
          testedAtUtc: new Date().toISOString(),
          nonDestructive: true
        };
      }
      setRestoreDrill(result);
      warnAuditFailure(
        await appendAudit(
          `NON-DESTRUCTIVE RESTORE DRILL: verified and reconstructed ${filename} in memory; ${result.userCount} users; no live records changed`,
          systemId
        )
      );
    } catch (error) {
      await showOperationalError('Non-destructive restore drill failed.', error, systemId, {
        fallback: 'The selected backup could not be rebuilt in memory. The records were not changed.'
      });
    } finally {
      setRestoreDrillLoading(false);
    }
  }
  async function restoreBackup(filename: string) {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (!root) return;
    const recovering = accessMode === 'read-only' && readOnlyRecovery?.systemId === systemId;
    let recoveryLease = false,
      restored = false;
    setRestoreSaving(true);
    startProcessing('Restore Backup', 'Verifying Selected Backup', 4, 'steps');
    try {
      if (recovering) {
        if (!isPortableRoot(root))
          throw new Error('Guided Read-Only backup recovery requires the R.A.P.T.O.R. Windows app.');
        updateProcessing('Taking Full Access', 1, 4, filename, 'steps');
        await upgradeLauncherSession();
        trackerWindow().__trackerAccessMode = 'full';
        const lease = await acquireLease(root, sessionId);
        if (!lease.acquired) throw new SessionLeaseLostError(leaseHolderMessage(lease));
        recoveryLease = true;
      }
      let created = restoreCandidates.find(item => item.filename === filename)?.created ?? new Date().toISOString(),
        data: {systems: SystemRecord[]; users: UserRecord[]; recognitionAliases: RecognitionAlias[]};
      if (isPortableRoot(root)) {
        const response = await requestRestore(
          (action, init) => portableRequest(root, action, init),
          systemId,
          filename,
          recovering ? requestConfirmation : undefined
        );
        restored = true;
        const normalized = decodeTrackerManifest(await response.json());
        if (!normalized || normalized.systems.length !== 1 || normalized.systems[0]?.id !== systemId)
          throw new Error('The restored records are invalid.');
        data = stripDemoData(normalized);
      } else {
        const verified = await readVerifiedBackup(root, filename, systemId);
        updateProcessing('Backing Up Current Records', 1, 4, filename, 'steps');
        await writeSystemManifest(root, systemId, systems, users);
        created = verified.created;
        data = verified.data;
      }
      updateProcessing('Writing Restored Records and Backup', 2, 4, `${data.users.length} user records`, 'steps');
      const restoredSystems = [...systems.filter(item => item.id !== systemId), ...data.systems],
        restoredUsers = [...users.filter(item => item.systemId !== systemId), ...data.users],
        restoredAliases = [
          ...recognitionAliases.filter(item => item.systemId !== systemId),
          ...data.recognitionAliases
        ];
      warnAuditFailure(await appendAudit(restoreAudit(filename, created, data.users.length, recovering), systemId));
      let restoredCount = data.users.length;
      // In guided recovery the check below makes the local copy, also on a computer that has none yet.
      if (!recovering)
        await writeSystemManifest(root, systemId, restoredSystems, restoredUsers, undefined, restoredAliases);
      else {
        updateProcessing('Checking the Restored Records and Audit Log', 3, 4, filename, 'steps');
        const verification = await verifyMappedStorageHealth(root, systemId, true);
        if (verification.manifest)
          restoredCount = (await applyVerifiedSystemManifest(systemId, verification.manifest)).users.length;
        recordVerificationRecovery(systemId, verification);
        setAccessMode('full');
        setReadOnlyRecovery(null);
        lastActivity.current = Date.now();
        setSessionState('active');
        setSessionMessage(
          `Full Access reopened after restoring a verified backup. ${verificationSessionNotice(verification)}`.trim()
        );
        updateHealth(systemId, {
          status: 'healthy',
          lastSaved: verification.saved,
          lastBackup: verification.backup,
          message: 'The restored records, backup and audit log were checked.'
        });
      }
      if (!recovering) {
        setSystems(restoredSystems);
        setUsers(restoredUsers);
        setRecognitionAliases(restoredAliases);
        setSelected(systemId);
      }
      setModal(null);
      setSyncText('Sync');
      finishProcessing('Restore Complete', 4, 4, `${restoredCount} user records in use.`, 'steps');
    } catch (error) {
      if (recovering) {
        if (recoveryLease) await releaseLease(root, sessionId).catch(() => undefined);
        await downgradeLauncherSession().catch(() => undefined);
        trackerWindow().__trackerAccessMode = 'read-only';
        setAccessMode('read-only');
        setSessionState('active');
      }
      if (error instanceof RestoreCancelledError) return failProcessing('Restore Cancelled', error.message);
      restored ||= restoredAnyway(error);
      const reported = await showOperationalError(restoreFailure(restored), error, systemId);
      updateHealth(systemId, {status: 'error', message: reported.detail});
      failProcessing(restored ? 'Backup Restored, Not Yet Checked' : 'Restore Failed', reported.message);
    } finally {
      setRestoreSaving(false);
    }
  }
  async function verifyStorage() {
    const systemId = effectiveSelected,
      root = rootFor(systemId);
    if (!root) return;
    updateHealth(systemId, {status: 'checking', message: 'Checking the records, backup and audit log…'});
    startProcessing('Storage Verification', 'Checking the Records, Backup and Audit Log', 3, 'checks');
    try {
      const result = await verifyMappedStorageHealth(root, systemId, true),
        detail = `Records, backup ${result.filename} and ${result.auditEntries} audit-log entries checked.${result.checksumInitialized ? ' First check recorded for these older records.' : ''}${result.backupRecoveryWarning ? ` ${result.backupRecoveryWarning}` : ''}`;
      recordVerificationRecovery(systemId, result);
      updateProcessing('Recording Verification Result', 2, 3, detail, 'checks');
      updateHealth(systemId, {
        status: 'healthy',
        lastSaved: laterTimestamp(storageHealth[systemId]?.lastSaved, result.saved),
        lastBackup: result.backup,
        message: detail
      });
      warnAuditFailure(
        await appendAudit(
          `VERIFY STORAGE: live database SHA-256 ${result.manifestSha256}, newest valid backup snapshot, and audit hash chain passed integrity checks`,
          systemId
        )
      );
      finishProcessing('Storage Verification Complete', 3, 3, detail, 'checks');
    } catch (error) {
      const reported = await reportOperationalError('Storage verification failed.', error, systemId, {audit: false});
      updateHealth(systemId, {status: 'error', message: reported.detail});
      failProcessing(
        'Storage Verification Failed',
        `${reported.message}\n\nThis error is not in the audit log because the system folder or its audit log could not be verified. It was written to the daily error report if that folder was writable.`
      );
    }
  }
  async function openAuditLog() {
    const root = rootFor(effectiveSelected);
    if (!root) {
      notify(
        `Map ${system ? `the system folder for ${system.name}` : 'the selected system folder'} before opening its audit log. The audit log is kept in that folder.`,
        'warning',
        'Audit Log Unavailable'
      );
      return;
    }
    setAuditView(null);
    setAuditError('');
    setAuditLoading(true);
    setModal('audit');
    try {
      if (isPortableRoot(root)) {
        const response = await portableRequest(root, 'audit-view');
        setAuditView(await decodeJsonResponse(response, 'Audit log view', decodeAuditViewResponse));
      } else {
        const result = await verifyBrowserAudit(await browserSupportDirectory(root, 'Audit Logs'));
        setAuditView({
          healthy: true,
          entries: result.entries,
          files: result.files,
          legacyFiles: result.legacyFiles,
          firstTimestamp: result.firstTimestamp,
          lastTimestamp: result.lastTimestamp,
          headHash: result.headHash,
          recent: result.recent
        });
      }
    } catch (error) {
      const reported = await reportOperationalError('Audit log verification failed.', error, effectiveSelected, {
        audit: false,
        fallback: 'The audit log could not be read or verified.'
      });
      setAuditError(
        `${reported.message}\n\nThis error was not added to the audit log. Nothing is added to an audit log that fails verification.`
      );
    } finally {
      setAuditLoading(false);
    }
  }
  async function openOperatorDirectory() {
    const root = rootFor(effectiveSelected);
    if (!root || !isPortableRoot(root)) {
      notify(
        'Map the selected information system folder in the portable Windows application before viewing its Operator Directory.',
        'warning',
        'Operator Directory Unavailable'
      );
      return;
    }
    setOperatorDirectory([]);
    setOperatorDirectoryError('');
    setOperatorDirectoryLoading(true);
    setModal('operators');
    try {
      const response = await portableRequest(root, 'operators'),
        result = await decodeJsonResponse(
          response,
          'Operator directory',
          decodeOperatorDirectoryResponse,
          5 * 1024 * 1024
        );
      setOperatorDirectory(result.operators);
    } catch (error) {
      setOperatorDirectoryError(
        (
          await reportOperationalError('Operator Directory verification failed.', error, effectiveSelected, {
            audit: false,
            fallback: 'The verified operator list could not be read.'
          })
        ).message
      );
    } finally {
      setOperatorDirectoryLoading(false);
    }
  }
  async function downloadAuditAnchor() {
    if (!auditView || !system) return;
    try {
      const receipt = await createAuditAnchorReceipt({
        operator: currentActor(),
        applicationVersion,
        ruleSetVersion: complianceRuleSetVersion,
        system: {id: system.id, name: system.name},
        audit: {
          entries: auditView.entries,
          files: auditView.files,
          firstTimestamp: auditView.firstTimestamp,
          lastTimestamp: auditView.lastTimestamp,
          headHash: auditView.headHash
        }
      });
      downloadJsonFile(
        `${safeFilePart(system.name)}_Audit_Anchor_${receipt.record.generatedAtUtc.slice(0, 10).replaceAll('-', '')}.json`,
        receipt
      );
      warnAuditFailure(
        await appendAudit(
          `EXPORT INDEPENDENT AUDIT RECEIPT: entries ${receipt.record.audit.entries}; chain head ${receipt.record.audit.headHash}; receipt SHA-256 ${receipt.recordSha256}`,
          system.id
        )
      );
    } catch (error) {
      await showOperationalError('Independent audit receipt generation failed.', error, system.id, {
        fallback: 'The independent audit receipt could not be generated.'
      });
    }
  }
  const pendingCleanupCount = pendingSync
      ? pendingSync.archiveCandidates.length +
        pendingSync.zipCandidates.length +
        pendingSync.reworkCandidates.length +
        pendingSync.collisionCandidates.length
      : 0,
    // Updates an unfinished Sync review has not applied yet; the header offers the review again while any remain.
    pendingReviewCount = pendingSync
      ? pendingSync.candidates.length +
        pendingSync.newUsers.length +
        pendingSync.disabledStatusUpdates.length +
        pendingSync.reactivationCandidates.length
      : 0,
    directoryAsOfMinute = Math.floor(Date.now() / 60_000),
    canWrite = accessModeCanWrite(accessMode) && sessionState === 'active',
    displayedSessionSummary: SessionChangeSummary =
      processing?.state === 'running' && processing.title === 'Commit Session'
        ? {...sessionChangeSummary, state: 'committing', message: processing.detail ?? processing.phase}
        : sessionChangeSummary;
  const modalLabel =
    modal === 'systems'
      ? system
        ? 'Edit System'
        : 'Set Up Your Information System'
      : modal === 'organizations'
        ? 'Manage Organizations'
        : modal === 'contacts'
          ? 'Organization Contacts'
          : modal === 'share'
            ? 'Share with Organizations'
            : modal === 'organization-status'
              ? 'Organization Status File'
              : modal === 'add'
                ? 'Add User'
                : modal === 'messages'
                  ? 'Contact Users'
                  : modal === 'report'
                    ? 'Compliance Snapshot'
                    : modal === 'user'
                      ? 'User Record'
                      : modal === 'renamer'
                        ? 'Document Renamer'
                        : modal === 'unarchive'
                          ? 'Unarchive Evidence'
                          : modal === 'reconciliation'
                            ? 'Reconciliation Center'
                            : modal === 'sync-review'
                              ? 'Review Sync Results'
                              : modal === 'last-results'
                                ? 'Last Results'
                                : modal === 'restore'
                                  ? 'Restore Backup'
                                  : modal === 'audit'
                                    ? 'Audit Log'
                                    : modal === 'operators'
                                      ? 'Operator Directory'
                                      : modal === 'colors'
                                        ? 'Color Scheme'
                                        : modal === 'saar-form'
                                          ? 'DD 2875 Form'
                                          : modal === 'saar-requests'
                                            ? 'SAAR Requests'
                                            : 'R.A.P.T.O.R. Dialog';
  // Read once per render, so the JSX below can narrow it.
  const windowsUser = trackerWindow().__windowsUser;
  return (
    <main
      className={['app', dark ? 'dark' : '', accessMode === 'read-only' ? 'read-only-mode' : '']
        .filter(Boolean)
        .join(' ')}
    >
      <a className="skip-link" href="#user-directory">
        Skip to User Directory
      </a>
      <OperatorDashboardHeader
        dark={dark}
        onToggleTheme={() => setDark(!dark)}
        accessMode={accessMode}
        sessionState={sessionState}
        syncRunning={syncRunning}
        canWrite={canWrite}
        portableHost={Boolean(trackerWindow().__portableHost)}
        system={system}
        selectedSystemId={effectiveSelected}
        folderName={folderNames[effectiveSelected]}
        version={applicationVersion}
        syncText={syncText}
        pendingCleanupCount={pendingCleanupCount}
        pendingReviewCount={pendingReviewCount}
        storageStatus={health.status}
        sessionChanges={displayedSessionSummary}
        onMap={() => void mapFolder()}
        onSync={() => void openSyncScope()}
        onStopSync={stopSync}
        onCleanup={() => setModal('sync-review')}
        onCommit={() => void commitSession()}
        onLogOff={() => void logOff()}
        onManageSystems={() => setModal('systems')}
        onManageOrganizations={() => setModal('organizations')}
        onContacts={() => setModal('contacts')}
        onUnarchive={() => setModal('unarchive')}
        onOperatorDirectory={() => void openOperatorDirectory()}
        onReconciliation={() => void openReconciliation()}
        onLastResults={() => {
          setModal('last-results');
          void loadLastResults(effectiveSelected, false).catch(() => undefined);
        }}
        onAuditLog={() => void openAuditLog()}
        onOpenWorkspace={() => void openLocalWorkspace()}
        onColorScheme={() => setModal('colors')}
        onSaarForm={() => setModal('saar-form')}
        onSaarRequests={() => setModal('saar-requests')}
        onRestore={() => void openRestore()}
        onContactUsers={openContactUsers}
        onComplianceSnapshot={() => {
          setReportPreset(undefined);
          setModal('report');
        }}
        onSwitchAccess={() => void switchAccessMode()}
        switchAccessDisabled={syncRunning || sessionState !== 'active' || !rootFor(effectiveSelected)}
        fullAccessWarning={fullAccessActive ? fullAccessLost : null}
      />
      <PendingPublicationLayer
        root={accessMode === 'read-only' && sessionState === 'active' ? rootFor(effectiveSelected) : undefined}
      />
      <StorageHealthCard
        health={health}
        changes={displayedSessionSummary}
        snapshot={snapshotView}
        canVerify={canWrite}
        verifyDisabled={!rootFor(effectiveSelected) || health.status === 'saving' || health.status === 'checking'}
        onVerify={() => void verifyStorage()}
        recoveryDisabled={syncRunning || !recoveryRequest || !trackerWindow().__portableHost}
        onRecovery={() => void recovery.show()}
      />
      {!snapshotView && (
        <Suspense fallback={null}>
          <RecoveryCenterLayer recovery={recovery} canWrite={canWrite} onRetrySync={() => void openSyncScope()} />
        </Suspense>
      )}
      <LiveProcessingStatus
        source={processingLive}
        history={operationHistory}
        onDismiss={() => setProcessing(null)}
        onClearHistory={clearOperationHistory}
      />
      <section className="stats">
        <article>
          <span>Active Users</span>
          <strong>{stats.activeUsers}</strong>
          <small>{system ? 'Excludes Disabled and In Progress Users' : 'No System Selected'}</small>
        </article>
        <button className="stat-card in-progress-card" onClick={showInProgressUsers}>
          <span>In Progress Users</span>
          <strong>{stats.inProgressUsers}</strong>
          <small>Accounts Still Being Created</small>
          <em className="stat-action">
            Show in Directory <span aria-hidden="true">→</span>
          </em>
        </button>
        <button className="stat-card ok" onClick={() => showCompliance(complianceLabels.compliant)}>
          <span>Compliant Users</span>
          <strong>{stats.compliantUsers}</strong>
          <small>Every Required Item Current</small>
          <em className="stat-action">
            Show in Directory <span aria-hidden="true">→</span>
          </em>
        </button>
        <div className="stat-group">
          <button className="stat-card bad" onClick={() => showCompliance(complianceLabels.notCompliant)}>
            <span>Not Compliant Users</span>
            <strong>{stats.nonCompliantUsers}</strong>
            <small>An Item Missing or Overdue</small>
            <em className="stat-action">
              Show in Directory <span aria-hidden="true">→</span>
            </em>
          </button>
          {stats.onlyUnderException > 0 && (
            <button className="link-button stat-sub" onClick={() => showCompliance(complianceFilterOnlyUnderException)}>
              {stats.onlyUnderException} only under exception <span aria-hidden="true">→</span>
            </button>
          )}
        </div>
        <button className="stat-card due-soon" onClick={() => showStatus('Due Within 30 Days')}>
          <span>Users Due Within 30 Days</span>
          <strong>{stats.due.users}</strong>
          <small>{issueItemsLabel(stats.due, 'due')}</small>
          <em className="stat-action">
            Show in Directory <span aria-hidden="true">→</span>
          </em>
        </button>
        <button className="stat-card overdue-card" onClick={() => showStatus('Overdue')}>
          <span>Users Overdue</span>
          <strong>{stats.overdue.users}</strong>
          <small>{issueItemsLabel(stats.overdue, 'overdue')}</small>
          <em className="stat-action">
            Show in Directory <span aria-hidden="true">→</span>
          </em>
        </button>
        <button className="stat-card bad" onClick={() => showStatus('Missing')}>
          <span>Users Missing Items</span>
          <strong>{stats.missing.users}</strong>
          <small>{issueItemsLabel(stats.missing, 'missing')}</small>
          <em className="stat-action">
            Show in Directory <span aria-hidden="true">→</span>
          </em>
        </button>
      </section>
      <ComplianceTrendChart
        users={trendUsers}
        filtered={trendUsers.length !== stats.activeUsers}
        statusFile={Boolean(snapshotView)}
      />
      <section className="directory" id="user-directory" tabIndex={-1} aria-label="User Directory">
        <DirectoryHeader
          title={system?.name}
          canWrite={canWrite}
          hasSystem={!!system}
          hasUsers={!!systemUsers.length}
          hasVisibleUsers={!!visible.length}
          query={query}
          accountFilter={accountFilter}
          emailFilter={emailFilter}
          saarFilter={saarFilter}
          organizationFilter={orgFilter}
          affiliationFilter={affiliationFilter}
          roleFilter={roleFilter}
          privilegedTypeFilter={privTypeFilter}
          artifactFilter={artifactFilter}
          statusFilter={statusFilter}
          complianceFilter={complianceFilter}
          setComplianceFilter={setComplianceFilter}
          organizations={orgs}
          affiliatedOrganizations={affiliatedOrganizations}
          privilegedTypes={privilegedTypes}
          artifactKinds={artifactKinds}
          directoryColumns={directoryColumns}
          visibleColumnKinds={visibleColumnKinds}
          setQuery={setQuery}
          setAccountFilter={setAccountFilter}
          setEmailFilter={setEmailFilter}
          setSaarFilter={setSaarFilter}
          setOrganizationFilter={setOrgFilter}
          setAffiliationFilter={setAffiliationFilter}
          setRoleFilter={setRoleFilter}
          setPrivilegedTypeFilter={setPrivTypeFilter}
          setArtifactFilter={setArtifactFilter}
          setStatusFilter={setStatusFilter}
          setVisibleColumnKinds={setVisibleColumnKinds}
          onFiltersChanged={() => setDirectoryPageIndex(0)}
          onReset={resetFilters}
          onSnapshot={() => setModal('share')}
          onContacts={() => setModal('contacts')}
          onExport={exportDirectoryCsv}
          onAdd={() => setModal('add')}
        />
        {/* The page controls sit outside the table's scroll box, so scrolling the columns sideways keeps them on
            screen. */}
        <div ref={directoryTopPager}>
          <DirectoryPagination
            {...directoryPage}
            pageSize={directoryRowsPerPage}
            onPage={setDirectoryPageIndex}
            onPageSize={changeDirectoryPageSize}
            announce
            emptyMessage={directoryEmptyMessage}
          />
        </div>
        {/* The column hint sits directly above the table it describes, below the top page controls. */}
        <SidewaysScrollHint target={directoryTable} />
        <div className="table-wrap" ref={directoryTable}>
          <table className={shownColumns.length > 3 ? 'wide-directory' : ''}>
            <caption className="visually-hidden">User Directory</caption>
            {visible.length > 0 && (
              <thead>
                <tr>
                  <SortableHeading column="user" label="User" sort={effectiveDirectorySort} onSort={sortDirectory} />
                  <SortableHeading
                    column="compliance"
                    label="Compliance"
                    sort={effectiveDirectorySort}
                    onSort={sortDirectory}
                  />
                  <SortableHeading
                    column="organization"
                    label="Organization"
                    sort={effectiveDirectorySort}
                    onSort={sortDirectory}
                  />
                  <th scope="col">Role</th>
                  {roleFilter !== 'General' && <th scope="col">Privileged User Type</th>}
                  {shownColumns.map(([label, kind]) => (
                    <SortableHeading
                      key={kind}
                      column={kind}
                      label={label}
                      sort={effectiveDirectorySort}
                      onSort={sortDirectory}
                    />
                  ))}
                </tr>
              </thead>
            )}
            <tbody>
              {directoryPage.items.map(u => (
                <DirectoryRow
                  key={u.id}
                  user={u}
                  columns={shownColumns}
                  showPrivilegedTypes={roleFilter !== 'General'}
                  asOfMinute={directoryAsOfMinute}
                  saarWaitingOn={saarWaitingOnByUser.get(u.id)}
                  onOpen={openDirectoryUser}
                />
              ))}
            </tbody>
          </table>
          {!visible.length && (
            <div className="empty">
              <p>{directoryEmptyMessage}</p>
              {system && !directoryListedUsers.length && canWrite && (
                <>
                  <p>Add a user, or run Sync to find users in the system folder.</p>
                  <button type="button" className="secondary" onClick={() => setModal('add')}>
                    + Add User
                  </button>
                </>
              )}
              {system && directoryFiltersSet && (
                <button type="button" className="secondary" onClick={resetFilters}>
                  Reset Filters
                </button>
              )}
              {system && onlyDisabledUsers && !directoryFiltersSet && (
                <button
                  type="button"
                  className="secondary"
                  onClick={() => {
                    setAccountFilter('Disabled users');
                    setDirectoryPageIndex(0);
                  }}
                >
                  Show Disabled Users
                </button>
              )}
            </div>
          )}
        </div>
        <DirectoryPagination
          {...directoryPage}
          pageSize={directoryRowsPerPage}
          onPage={setDirectoryPageIndex}
          onPageSize={changeDirectoryPageSize}
          onPaged={step => {
            // The table scrolls inside its own box, so both the page and the box go back to the first rows, and
            // the keyboard moves to the same button in the top pager, which is now in view.
            const wrap = directoryTable.current,
              top = directoryTopPager.current;
            if (!wrap) return;
            top?.scrollIntoView?.({block: 'start'});
            wrap.scrollTop = 0;
            (
              top?.querySelector<HTMLButtonElement>(`[data-page-step="${step}"]:not([disabled])`) ??
              top?.querySelector<HTMLButtonElement>('[data-page-step]:not([disabled])')
            )?.focus();
          }}
        />
      </section>
      {canWrite && syncScopeOpen && (
        <AccessibleModal label="Choose Sync Mode and Scope" onClose={() => setSyncScopeOpen(false)}>
          <SyncScopeModal
            organizations={syncOrganizations}
            hasPendingResults={!!pendingSync}
            outlook={
              <OutlookIntakePanel
                systemId={effectiveSelected}
                users={users}
                noticePolicies={systems.find(item => item.id === effectiveSelected)?.organizationNoticePolicies}
                request={outlookRequest(effectiveSelected)}
              />
            }
            onStart={(forceFull, organization, syncMode) => {
              setSyncScopeOpen(false);
              void sync(forceFull, organization, syncMode);
            }}
          />
        </AccessibleModal>
      )}
      {trackerWindow().__portableHost && windowsUser && !operatorFullName ? (
        <OperatorIdentityGate windowsUser={windowsUser} onSave={saveOperatorIdentity} />
      ) : (
        accessMode === 'unselected' && (
          <AccessModeGate
            blocked={!!passphraseRequest}
            onReadOnly={() => void chooseAccessMode('read-only')}
            onFull={() => void chooseAccessMode('full')}
            onOpenSnapshot={openOrganizationStatusFile}
          />
        )
      )}
      {modal && (
        <AccessibleModal
          label={modalLabel}
          onClose={() => setModal(null)}
          closeDisabled={restoreSaving}
          backdropClassName={modal === 'evidence' ? 'evidence-backdrop' : ''}
          contentClassName={
            modal === 'evidence'
              ? 'evidence-modal'
              : modal === 'renamer'
                ? 'evidence-modal renamer-modal'
                : modal === 'saar-requests'
                  ? 'saar-modal'
                  : ''
          }
        >
          {system && (
            <SystemTimeZoneGate
              system={system}
              editorReady={
                accessMode === 'full' &&
                sessionState === 'active' &&
                !modal &&
                !!rootFor(system.id) &&
                trackerWindow().__activeSystemId === system.id
              }
              onSave={async timeZone => {
                await updateInformationSystem({...system, timeZone});
              }}
            />
          )}
          {modal === 'systems' && (
            <Suspense fallback={null}>
              <SystemsModal
                system={system}
                setSystems={setSystems}
                folderName={system ? folderNames[system.id] : undefined}
                onMap={systemId => void mapFolder(systemId)}
                onReplace={systemId => {
                  setModal(null);
                  void mapFolder(systemId, {replace: true});
                }}
                onEdit={updateInformationSystem}
              />
            </Suspense>
          )}{' '}
          {((modal === 'organizations' && rootFor(effectiveSelected)) || modal === 'contacts') && system && (
            <OrganizationContactsModal
              key={modal}
              system={system}
              users={systemUsers}
              services={organizationServices}
              canWrite={canWrite}
              manage={modal === 'organizations'}
              onContacts={async organizationContacts => {
                await updateInformationSystem({...system, organizationContacts});
              }}
              onNoticePolicies={async organizationNoticePolicies => {
                await updateInformationSystem({...system, organizationNoticePolicies});
              }}
            />
          )}{' '}
          {modal === 'organization-status' && system && (
            <OrganizationStatusModal
              system={system}
              users={systemUsers}
              services={organizationServices}
              initialOrganization={statusOrganization}
            />
          )}{' '}
          {modal === 'share' && system && (
            <ShareWithOrganizationsModal
              system={system}
              users={systemUsers}
              services={organizationServices}
              onPdf={(organizations, emailing) => {
                setReportPreset({systemIds: [system.id], organizations, emailing});
                setModal('report');
              }}
              onStatusFile={organization => {
                setStatusOrganization(organization);
                setModal('organization-status');
              }}
            />
          )}{' '}
          {modal === 'add' && system && (
            <Suspense fallback={null}>
              <AddUser
                system={system}
                organizations={orgs}
                existingUsers={users.filter(item => item.systemId === system.id)}
                onAdd={u => {
                  setUsers(x => [...x, u]);
                  setCloseAfterFiling(saarReturn);
                  setModal(saarReturn ? 'saar-requests' : null);
                }}
                initialSaar={handoffSaar}
                onInitialSaarUsed={() => setHandoffSaar(undefined)}
              />
            </Suspense>
          )}{' '}
          {modal === 'messages' && (
            <Suspense fallback={null}>
              <MessageAutomation
                key={`${messagePreset}:${messageView}:${effectiveSelected}`}
                systems={systems}
                users={users}
                initialState={messagePreset}
                initialSystem={effectiveSelected}
                initialView={messageView}
                onShareWithOrganizations={system ? () => setModal('share') : undefined}
                onRecordNotices={recordNotificationDraft}
                onOrganizationNotice={async (organization, entries) =>
                  (await prepareOrganizationNoticeDraft(effectiveSelected, organization, entries)).message
                }
                onIndividualDraft={async (user, issues) =>
                  (await prepareIndividualNotificationDraft(user, issues)).message
                }
              />
            </Suspense>
          )}{' '}
          {modal === 'report' && (
            <Suspense fallback={null}>
              <ComplianceReportModal
                systems={systems}
                users={users}
                preset={reportPreset}
                onProcessing={setProcessing}
                persistSystem={async systemId => {
                  const root = rootFor(systemId);
                  if (!root) throw new Error('The selected system folder is not mapped.');
                  await writeSystemManifest(root, systemId, systems, users);
                }}
              />
            </Suspense>
          )}{' '}
          {modal === 'user' && activeUser && system && (
            <Suspense fallback={null}>
              <UserModal
                user={activeUser}
                initialSaar={handoffSaar}
                onInitialSaarUsed={() => setHandoffSaar(undefined)}
                system={systems.find(s => s.id === activeUser.systemId) ?? system}
                organizations={orgs}
                onSave={saveUser}
                onSaved={() => {
                  setCloseAfterFiling(saarReturn);
                  setModal(saarReturn ? 'saar-requests' : null);
                }}
                onEditInfo={editUserInformation}
                onDelete={deleteUserRecord}
                onPreview={(user, artifact) => void openEvidenceLocation(user, artifact)}
                onPrepareNotification={prepareIndividualNotificationDraft}
                onOpenSaarRequests={system?.id === activeUser.systemId ? () => setModal('saar-requests') : undefined}
              />
            </Suspense>
          )}{' '}
          {modal === 'renamer' && system && recoveryRoot && (
            <Suspense fallback={null}>
              <DocumentRenamerModal
                key={effectiveSelected}
                system={system}
                users={systemUsers}
                root={recoveryRoot}
                onProcessing={setProcessing}
                onRenamesQueued={async moves => {
                  const {named, users: next} = retargetQueuedRenames(latestUsers.current, effectiveSelected, moves);
                  if (next !== latestUsers.current) {
                    await writeSystemManifest(recoveryRoot, effectiveSelected, systems, next);
                    latestUsers.current = next;
                    setUsers(next);
                  }
                  return named;
                }}
              />
            </Suspense>
          )}{' '}
          {modal === 'unarchive' && system && recoveryRoot && (
            <Suspense fallback={null}>
              <EvidenceUnarchiveModal
                key={effectiveSelected}
                system={system}
                root={recoveryRoot}
                onProcessing={setProcessing}
              />
            </Suspense>
          )}{' '}
          {modal === 'reconciliation' && (
            <Suspense fallback={null}>
              <ReconciliationModal
                issues={reconciliationIssues}
                loading={reconciliationLoading}
                error={reconciliationError}
                reportGenerating={reconciliationReportGenerating}
                reportStatus={reconciliationReportStatus}
                onGenerateReport={() => void generateReconciliationReport()}
                savedAt={reconciliationSavedAt}
                onRunAgain={() => void openReconciliation()}
              />
            </Suspense>
          )}{' '}
          {modal === 'last-results' && (
            <LastResultsPanel
              results={lastResults?.systemId === effectiveSelected ? lastResults : null}
              onOpenSync={() => setModal('sync-review')}
              onOpenReconciliation={() => {
                const saved = lastResults?.reconciliation;
                if (!saved) return;
                setReconciliationIssues(saved.issues);
                setReconciliationError('');
                setReconciliationLoading(false);
                setReconciliationReportStatus('');
                setReconciliationSavedAt(saved.savedAtUtc);
                setModal('reconciliation');
              }}
              onDiscard={kind => void discardLastResult(kind)}
            />
          )}{' '}
          {modal === 'sync-review' && pendingSync && (
            <Suspense fallback={null}>
              <SyncReview
                key={`${pendingSync.systemId}:${pendingSync.candidates.length}:${pendingSync.newUsers.length}:${pendingCleanupCount}`}
                pending={pendingSync}
                busy={processing?.state === 'running'}
                onMoveToNewSaars={
                  fullAccessActive && isPortableRoot(pendingSync.handle)
                    ? items => moveSaarReturnsToNewSaars(pendingSync, items)
                    : undefined
                }
                onApply={(
                  candidateIds,
                  reactivationUserIds,
                  discoveredUsers,
                  archiveIds,
                  zipIds,
                  reworkIds,
                  collisionResolutions
                ) =>
                  void applyVerifiedSync(
                    candidateIds,
                    reactivationUserIds,
                    discoveredUsers,
                    archiveIds,
                    zipIds,
                    reworkIds,
                    collisionResolutions
                  )
                }
              />
            </Suspense>
          )}{' '}
          {modal === 'restore' && (
            <Suspense fallback={null}>
              <RestoreModal
                candidates={restoreCandidates}
                loading={restoreLoading}
                saving={restoreSaving}
                guided={accessMode === 'read-only'}
                drill={restoreDrill}
                drillLoading={restoreDrillLoading}
                onDrill={filename => void runRestoreDrill(filename)}
                onRestore={filename => void restoreBackup(filename)}
              />
            </Suspense>
          )}{' '}
          {modal === 'audit' && (
            <Suspense fallback={null}>
              <AuditLogModal
                view={auditView}
                loading={auditLoading}
                error={auditError}
                onExportReceipt={() => void downloadAuditAnchor()}
              />
            </Suspense>
          )}{' '}
          {modal === 'colors' && (
            <Suspense fallback={null}>
              <ColorSchemeModal choice={colorScheme} onChoose={setColorScheme} />
            </Suspense>
          )}
          {modal === 'saar-requests' && system && (
            <Suspense fallback={null}>
              <SaarRequests
                system={system}
                users={users}
                canWrite={canWrite}
                actor={currentActor()}
                send={outlookRequest(system.id)}
                readEvidence={async (path, name) =>
                  new Uint8Array(
                    await (await portableFile({kind: 'portable', systemId: system.id, path, name})).arrayBuffer()
                  )
                }
                onSave={(requests, audit, deferred, patch) =>
                  saveSaarRequests(system.id, requests, audit, deferred, patch)
                }
                onAuditBatch={lines => auditSaarBatch(system.id, lines)}
                closeAfterFiling={closeAfterFiling}
                onCloseAfterFilingUsed={() => setCloseAfterFiling(undefined)}
                onFileCompletedSaar={(requestId, userId, file) => {
                  const target = userId ? users.find(item => item.id === userId) : undefined;
                  setHandoffSaar(file);
                  setSaarReturn(requestId);
                  if (target) {
                    setActiveUser(target);
                    setModal('user');
                  } else setModal('add');
                }}
              />
            </Suspense>
          )}
          {modal === 'saar-form' && effectiveSelected && (
            <Suspense fallback={null}>
              <SaarFormSetup
                systemId={effectiveSelected}
                request={outlookRequest(effectiveSelected)}
                canWrite={canWrite}
              />
            </Suspense>
          )}{' '}
          {modal === 'operators' && (
            <Suspense fallback={null}>
              <OperatorDirectoryModal
                operators={operatorDirectory}
                loading={operatorDirectoryLoading}
                error={operatorDirectoryError}
              />
            </Suspense>
          )}
        </AccessibleModal>
      )}
      {passphraseRequest && (
        <PassphrasePrompt
          onSubmit={async passphrase => {
            try {
              const parsed = await parseOrganizationStatusPackage(passphraseRequest.text, passphrase);
              passphraseRequest.resolve(parsed);
              setPassphraseRequest(null);
              return true;
            } catch (error) {
              // Only a passphrase that does not decrypt the file asks for it again; any other reason is shown as it is.
              if (error instanceof Error && /could not be opened\. Confirm the passphrase/.test(error.message))
                return false;
              return error instanceof Error ? error.message : 'Organization Status File could not be opened.';
            }
          }}
          onCancel={() => {
            passphraseRequest.resolve(null);
            setPassphraseRequest(null);
          }}
        />
      )}
      <NotificationCenter />
      <ConfirmationCenter />
      {legacyRecovery && (
        <LegacyWorkspaceRecoveryPanel
          storageId={legacyRecovery.storageId}
          logicalSystemId={legacyRecovery.logicalSystemId}
          status={legacyRecovery.status}
          onRecovered={completeLegacyWorkspaceRecovery}
          onContinueReadOnly={continueReadOnlyAfterLegacyRecovery}
        />
      )}{' '}
      {readOnlyRecovery && sessionState === 'active' && modal !== 'restore' && (
        <ReadOnlyRecoveryPanel
          recovery={readOnlyRecovery}
          onRetry={switchAccessMode}
          onRestore={openRestore}
          onContinue={() => setReadOnlyRecovery(null)}
        />
      )}{' '}
      {lastLogonNotice && (
        <LastLogonNotice
          record={lastLogonNotice.record}
          systemName={lastLogonNotice.systemName}
          onClose={closeLastLogon}
        />
      )}{' '}
      {(sessionState === 'idle' || sessionState === 'logged-off' || sessionState === 'blocked') && (
        <SessionLock
          accessMode={accessMode}
          state={sessionState}
          message={sessionMessage}
          portableHost={Boolean(trackerWindow().__portableHost)}
          onReconnect={reconnect}
          onEndSession={endBlockedSession}
        />
      )}
    </main>
  );
}
