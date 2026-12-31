import type {AuditEntry} from './audit-utils.ts';
import type {EvidenceCollisionClassification} from './cleanup-utils.ts';
import type {RenamerAnalysis} from './document-renamer-utils.ts';
import type {SyncIndexEntry} from './sync-utils.ts';
import type {SyncMode} from './sync-mode-utils.ts';
import type {SystemRecord, UserExtractionProvenance, UserRecord} from './domain/tracker-models.ts';
import type {SyncJobCheckpoint} from './application/sync-job-state.ts';
import type {SyncSaarReturn} from './application/sync-saar-returns.ts';
import type {CachedMappingContract} from './infrastructure/portable-contracts.ts';
import type {WaitingAuditLine} from './infrastructure/launcher-response-decoders.ts';

export type DirectoryWithEntries = FileSystemDirectoryHandle & {
  entries: () => AsyncIterableIterator<[string, FileSystemHandle]>;
};
export type PortableRoot = {kind: 'portable'; systemId: string; name: string};
export type StorageRoot = FileSystemDirectoryHandle | PortableRoot;
export type PortableFileRef = {kind: 'portable'; systemId: string; path: string; name: string};
export type BrowserFileRef = {
  kind: 'browser';
  path: string;
  name: string;
  parent: FileSystemDirectoryHandle;
  handle: FileSystemFileHandle;
};
export type EvidenceHandle = BrowserFileRef | PortableFileRef;
export type ScannedEvidence = {
  id: string;
  path: string;
  filename: string;
  ref: EvidenceHandle;
  size?: number | undefined;
  lastModifiedUnixMs?: number | undefined;
  unchanged?: boolean | undefined;
  encryptedPdf?: boolean | undefined;
  externalSharedAddition?: boolean | undefined;
};
export type ContentDuplicate = {sha256: string; files: {filename: string; path: string}[]};
export type IdentityConflict = {identity: string; detail: string; files: string[]};
export type DisabledStatusUpdate = {userId: string; filename: string; userLabel: string};
export type ReactivationCandidate = {
  userId: string;
  candidateId: string;
  filename: string;
  userLabel: string;
  activeDate: string;
  disabledDate: string;
};
export type SyncCandidate = {
  id: string;
  userId: string;
  kind: string;
  filename: string;
  path: string;
  status: string;
  organization?: string | undefined;
  email?: string | undefined;
  affiliatedOrganizations?: string[] | undefined;
  roles?: string[] | undefined;
  privilegedTypes?: string[] | undefined;
  extractionProvenance?: UserExtractionProvenance | undefined;
  /** Set when the file has the recorded filename but its SHA-256 differs from the recorded one (never preselected). */
  contentChanged?: {recordedSha256: string} | undefined;
  /** Set when the file is X.pdf and the recorded artifact is X.pdf.zip (never preselected). */
  committedNamesake?: {recordedFilename: string} | undefined;
};
export type ArchiveCandidate = {
  id: string;
  userId: string;
  kind: string;
  filename: string;
  path: string;
  currentFilename: string;
  requiresCandidateId?: string | undefined;
  retentionDisposition?: 'Archive' | 'Superseded' | undefined;
  reason?: string | undefined;
  archiveFilename?: string | undefined;
  /**
   * The recorded SHA-256, or that of the file itself, sent so the launcher can queue a committed file's archive without
   * reading it, and knows which file is meant when another one waits in the local copy with the same name.
   */
  sha256?: string | undefined;
  /**
   * The caller drops this file from the records and records no archive name (Clean Up's superseded archive, the
   * file of a collision that is not kept, a flattened SAAR), so a queued archive is applied at Commit with neither name recorded.
   */
  dropFromRecords?: boolean | undefined;
  ref: EvidenceHandle;
};
export type ZipCandidate = {id: string; filename: string; path: string; ref: EvidenceHandle};
export type ReworkCandidate = {id: string; filename: string; path: string; reason: string; ref: EvidenceHandle};
export type UnarchiveCandidate = {
  path: string;
  filename: string;
  folder: string;
  size: number;
  /** Its PDF already waits in the local copy for Commit. */
  extracted?: boolean | undefined;
  selected: boolean;
  error?: string | undefined;
};
export type CollisionStage = 'Filename Normalization' | 'Document-Type Organization' | 'PDF Compression';
export type CollisionCandidate = {
  id: string;
  stage: CollisionStage;
  classification: EvidenceCollisionClassification;
  kind: string;
  userId?: string | undefined;
  incoming: ScannedEvidence;
  existing: ScannedEvidence;
  targetPath: string;
  targetFilename: string;
  targetFolder?: string | undefined;
  incomingSha256?: string | undefined;
  existingSha256?: string | undefined;
  hashError?: string | undefined;
};
export type CollisionResolution = {id: string; keep: 'existing' | 'incoming'};
export type PossibleExistingUserMatch = {userId: string; label: string; reason: string; score: number};
export type SyncNewUser = {
  id: string;
  record: UserRecord;
  source: string;
  emailRequired?: boolean | undefined;
  /** Proposed from a file name alone: the record holds no document, because the named file fails the filename gate. */
  filenameOnly?: boolean | undefined;
  /**
   * For each of the person's files with unknown words right after the name: the name words, then those words. The
   * file may name a user by them and not by the first two words, so the possible-match check reads them.
   */
  filenameWords?: string[][] | undefined;
  missingOfficialEmail?: boolean | undefined;
  encryptedFilenameOverride?: boolean | undefined;
  possibleMatches?: PossibleExistingUserMatch[] | undefined;
  matchToUserId?: string | undefined;
  confirmedNewUser?: boolean | undefined;
};
export type ScanRejection = {
  filename: string;
  reason: string;
  path?: string | undefined;
  ref?: EvidenceHandle | undefined;
  unchanged?: boolean | undefined;
};
export type DeleteEvidenceScanResult = {evidence: ScannedEvidence[]; rejected: ScanRejection[]; scanned: number};
export type ActiveEvidenceRecovery = {
  restored: {
    userId: string;
    kind: string;
    filename: string;
    source: string;
    path: string;
    alreadyActive?: boolean | undefined;
    /** The launcher left the move for Commit. */
    queued?: boolean | undefined;
  }[];
  errors: {userId: string; filename: string; message: string}[];
  checked: number;
};
/** baseSaveGeneration: the system's save generation the review was built from (see sync-review-guard). */
export type PendingSync = {
  baseSaveGeneration?: number | undefined;
  systemId: string;
  handle: StorageRoot;
  mode: SyncMode;
  fullRescan: boolean;
  organization?: string | undefined;
  syncJob?: SyncJobCheckpoint | undefined;
  syncRunIds: string[];
  scanned: number;
  unchanged: number;
  validated: number;
  ignored: number;
  scanDurationMs: number;
  systems: SystemRecord[];
  users: UserRecord[];
  evidence: ScannedEvidence[];
  externalSharedAdditions: ScannedEvidence[];
  candidates: SyncCandidate[];
  archiveCandidates: ArchiveCandidate[];
  zipCandidates: ZipCandidate[];
  reworkCandidates: ReworkCandidate[];
  /** The new path of each file whose move this run left for the next Commit (absent when it left none). */
  queuedMoves?: string[] | undefined;
  /** Files that belong to an open SAAR request; listed unticked and left in place (absent in reviews saved before it). */
  saarRequestReturns?: SyncSaarReturn[] | undefined;
  collisionCandidates: CollisionCandidate[];
  newUsers: SyncNewUser[];
  disabledStatusUpdates: DisabledStatusUpdate[];
  /** DISABLED SAARs this Sync's Archive preflight moved, or queued to move at Commit, to a SAAR Archive (archived path and filename). */
  preflightDisabledSaars?: {path: string; filename: string}[] | undefined;
  reactivationCandidates: ReactivationCandidate[];
  unmatched: string[];
  rejected: ScanRejection[];
  contentDuplicates: ContentDuplicate[];
  identityConflicts: IdentityConflict[];
};
export type BrowserScanCacheState = {
  previous: Map<string, SyncIndexEntry>;
  next: SyncIndexEntry[];
  unchanged: number;
  validated: number;
  ignored: number;
};
export type AuditView = {
  healthy: boolean;
  entries: number;
  files: number;
  legacyFiles: number;
  firstTimestamp?: string | null | undefined;
  lastTimestamp?: string | null | undefined;
  headHash: string;
  recent: AuditEntry[];
  /** The lines that wait for Commit on this computer (AuditViewResponse); not set in browser mode. */
  waitingCount?: number | undefined;
  waiting?: WaitingAuditLine[] | undefined;
};
export type CachedMapping = CachedMappingContract;
export type StorageHealth = {
  status: 'unmapped' | 'saving' | 'healthy' | 'error' | 'checking';
  lastSaved?: string | undefined;
  lastBackup?: string | undefined;
  lastSync?: string | undefined;
  message?: string | undefined;
};
export type RenamerPreview = {
  loading: boolean;
  filename: string;
  path: string;
  url?: string | undefined;
  error?: string | undefined;
};
export type RenamerItem = RenamerAnalysis & {
  id: string;
  path: string;
  filename: string;
  ref: EvidenceHandle;
  size?: number | undefined;
  lastModifiedUnixMs?: number | undefined;
  selected: boolean;
  error?: string | undefined;
  pagesRead?: number | undefined;
  totalPages?: number | undefined;
};
export type RenamerReadResult = {item: RenamerItem; auditDetail: string};
export type SavedRenamerItem = Omit<RenamerItem, 'ref'>;
export type RenamerQueuePayload = {
  version: 1;
  ruleSetVersion: string;
  systemId: string;
  savedAtUtc: string;
  items: SavedRenamerItem[];
};
export type RenamerStats = {
  renamed: number;
  needsInput: number;
  collisions: number;
  skippedZips: number;
  skippedArchives: number;
};
