// Evidence files: storing, organizing, renaming, archiving, Rework, and collision handling, for both
// launcher and browser folders. Moved unchanged from app/page.tsx.
import {zip} from 'fflate';
import {InputError} from './input-error';
import {
  evidenceMoveBatchTimeoutMs,
  evidenceMoveOutcomes,
  runEvidenceMoveBatches,
  settleEach,
  type EvidenceMoveOutcome
} from './application/evidence-move-batch';
import type {MoveAnswers} from './application/move-answers';
import {waitForEvidenceReceipt} from './application/publication-progress';
import {sha256Bytes} from './backup-utils';
import {collisionArchiveFilename, distinctByPath} from './cleanup-utils';
import {mapWithConcurrency} from './concurrency-utils';
import {
  insideArchiveTree,
  organizationCleanupDirectory,
  organizationFromFolderPath,
  organizationStorageLocation,
  validOrganizationFolderName
} from './document-renamer-utils';
import {errorDetail, isMissingEvidenceError, oneLineText as oneLine} from './error-utils';
import {
  acceptsEvidenceExtension,
  assertDigitalSignature,
  evidenceFileLimit,
  inspectEvidenceBytes,
  validateReadableOrStrictEncryptedEvidence
} from './evidence-validation';
import {
  artifactKinds,
  artifactStorageFolder,
  canonicalArtifactKind,
  canonicalManualEvidenceFilename,
  disabledSaarFilename,
  manualEvidenceTarget,
  filenameMatchesKind,
  identityFromFilename,
  operatorMarkedIncomplete,
  organizationArtifactStorageFolder,
  parseDate,
  preserveEvidenceExtension,
  saarLabelFromFilename
} from './filename-utils';
import {validManifestArtifactPath} from './manifest-validation';
import {OperationTimeoutError, withOperationTimeout, withReadRetry} from './operation-timeout';
import {
  PortableRequestTimeoutError,
  SessionLeaseLostError,
  portableArchiveAction,
  portableNormalizeAction,
  portableOrganizeAction,
  portableRelabelAction,
  stopsQueuedMoves,
  portableReworkAction
} from './portable-request-utils';
import {readSaarFileCore, type SaarReadResult} from './application/saar-reader';
import {syncIndexChecksumFilename, syncIndexFilename, throwIfSyncCancelled} from './sync-utils';
import {evidenceValidationCacheVersion} from './version';
import {
  activeUserProtectsEvidenceFromDeletion,
  archiveRetentionDisposition,
  evidenceBelongsToUserArchiveScope,
  hasActiveDuplicateEvidenceScope,
  requiresSaarFormClassification,
  type DeletionEvidenceUser
} from './workflow-utils';
import type {Artifact, UserRecord} from './domain/tracker-models';
import {newSaarsDirectory} from './domain/new-saars-folder.ts';
import type {
  ActiveEvidenceRecovery,
  ArchiveCandidate,
  BrowserFileRef,
  CollisionCandidate,
  DeleteEvidenceScanResult,
  EvidenceHandle,
  PortableFileRef,
  PortableRoot,
  ReworkCandidate,
  ScanRejection,
  ScannedEvidence,
  StorageRoot,
  ZipCandidate
} from './tracker-workflow-types';
import {
  archiveBatchPath,
  decodeArchiveResult,
  decodeUnarchiveBatchResult,
  directoryEntries,
  evidenceBatchPath,
  queuedReworkPaths,
  reworkBatchPath,
  type UnarchiveBatchResult
} from './evidence-storage-helpers';
import {relabelArtifactsForUserIdentity} from './application/user-information-edit';
import {atCommitSuffix} from './application/move-review.ts';
import {keptAfterCommitMessage} from './application/sync-run-moves.ts';
import {hasReworkMarker} from './rework-marker';
import {
  browserCleanupDirectory,
  browserFileExists,
  moveEvidenceToReworkInBrowser,
  moveUnacceptedFileToRework
} from './browser-rework';
import {verifyArchivedEvidenceExists} from './infrastructure/evidence-existence';
import {decodeJsonResponse} from './infrastructure/runtime-decoders';
import {
  decodeActiveEvidenceRecoveryResponse,
  decodeComplianceReportReceipt,
  decodeEvidenceExistsResponse,
  decodeEvidenceLocationsResponse,
  decodeReworkRetentionResponse,
  launcherSerializerByteLimit
} from './infrastructure/launcher-response-decoders';
import {
  decodeEvidenceFilenameResponse,
  decodeEvidenceStatusResponse,
  decodeOrganizationList,
  decodeOrganizationResponse,
  decodePathMutationResponse,
  decodeStoredEvidenceResponse
} from './infrastructure/portable-contracts';
import {
  browserSupportDirectory,
  currentActor,
  isPortableRoot,
  leaseFile,
  portableRequest,
  renamerQueueFilename,
  requireActiveLease
} from './storage-session';
import {
  isPortableFile,
  organizationArtifactDirectory,
  organizationIncomingDirectory,
  portableFile,
  saarReadTimeoutMs,
  safeFilePart,
  scanPathKey,
  withStorageMutationTimeout,
  writeTextFile
} from './system-storage';

export const zipFiles = (files: Record<string, Uint8Array>) =>
  withOperationTimeout(
    () =>
      new Promise<Uint8Array>((resolve, reject) =>
        zip(files, {level: 1}, (error, data) => (error ? reject(error) : resolve(data)))
      ),
    {timeoutMs: 120000, message: 'ZIP creation did not finish within two minutes. No source file was removed.'}
  );
export const extractPdfText = async (
  bytes: Uint8Array,
  maxPages = 15,
  options: {signal?: AbortSignal; timeoutMs?: number} = {}
) => (await import('./pdf-text')).extractPdfText(bytes, maxPages, options);
export const readSaarFormFields = async (bytes: Uint8Array) =>
  (await import('./pdf-check-client')).readSaarFieldsOffThread(bytes);
export async function readSaar(
  handle?: EvidenceHandle,
  signal?: AbortSignal,
  recoverOfficialEmailFromText = true
): Promise<SaarReadResult> {
  if (!handle)
    return {
      email: '',
      error: 'The SAAR file could not be opened.',
      emailRecoveryAttempted: recoverOfficialEmailFromText
    };
  try {
    return await withReadRetry(
      async operationSignal => {
        throwIfSyncCancelled(operationSignal);
        const file = await evidenceFile(handle, operationSignal);
        throwIfSyncCancelled(operationSignal);
        return await readSaarFileCore(file, recoverOfficialEmailFromText, operationSignal);
      },
      {
        timeoutMs: saarReadTimeoutMs,
        retryTimeoutMs: 60000,
        signal,
        message: 'The SAAR could not be read within 30 seconds.',
        retryMessage: 'The SAAR could not be read after one isolated retry within 60 seconds.'
      }
    );
  } catch (error) {
    throwIfSyncCancelled(signal);
    return {
      email: '',
      error: error instanceof OperationTimeoutError ? error.message : 'The SAAR file could not be opened.',
      emailRecoveryAttempted: recoverOfficialEmailFromText
    };
  }
}
export function saarAccountDate(read: SaarReadResult) {
  const value =
    read.disabledBySigned && read.disabledDate
      ? read.disabledDate
      : read.createdBySigned && read.createdDate
        ? read.createdDate
        : undefined;
  if (!value) return;
  const date = new Date(`${value}T00:00:00.000Z`);
  return Number.isNaN(date.getTime()) ? undefined : date;
}
export async function evidenceFile(ref: EvidenceHandle, signal?: AbortSignal) {
  throwIfSyncCancelled(signal);
  const file = isPortableFile(ref) ? await portableFile(ref, signal) : await ref.handle.getFile();
  throwIfSyncCancelled(signal);
  return file;
}
export async function readEvidencePayload(
  ref: EvidenceHandle,
  signal?: AbortSignal,
  timeoutMs = 30000,
  label = 'The evidence file'
) {
  return withReadRetry(
    async operationSignal => {
      throwIfSyncCancelled(operationSignal);
      const file = await evidenceFile(ref, operationSignal),
        bytes = new Uint8Array(await file.arrayBuffer());
      throwIfSyncCancelled(operationSignal);
      return {file, bytes};
    },
    {
      timeoutMs,
      retryTimeoutMs: Math.min(timeoutMs * 2, 120000),
      signal,
      message: `${label} could not be read within ${Math.ceil(timeoutMs / 1000)} seconds.`,
      retryMessage: `${label} could not be read after one isolated retry within ${Math.ceil(Math.min(timeoutMs * 2, 120000) / 1000)} seconds.`
    }
  );
}
export async function hashEvidenceContainer(ref: EvidenceHandle, filename: string, signal?: AbortSignal) {
  const {bytes} = await readEvidencePayload(ref, signal, 30000, filename);
  return sha256Bytes(bytes);
}
export async function hashEvidencePdf(ref: EvidenceHandle, filename: string, signal?: AbortSignal) {
  const {bytes} = await readEvidencePayload(ref, signal, 30000, filename),
    inspected = inspectEvidenceBytes(filename, bytes);
  return sha256Bytes(inspected.pdfBytes);
}
export type StoredEvidenceResult = {filename: string; path: string; sha256: string};
export function evidenceStoragePath(user: Pick<UserRecord, 'organization'>, kind: string, filename: string) {
  const folder = organizationArtifactStorageFolder(kind, user.organization);
  if (!folder) throw new Error(`No canonical folder is configured for ${kind}.`);
  return `Organizations/${safeFilePart(user.organization)}/${folder}/${filename}`;
}
export async function reconcilePortableEvidenceWrite(
  root: PortableRoot,
  user: Pick<UserRecord, 'organization' | 'last' | 'first'>,
  kind: string,
  filename: string,
  sha256: string,
  signal?: AbortSignal
) {
  const query = `evidence-status?organization=${encodeURIComponent(user.organization)}&kind=${encodeURIComponent(kind)}&filename=${encodeURIComponent(filename)}&sha256=${encodeURIComponent(sha256)}`;
  for (let attempt = 0; attempt < 4; attempt++) {
    throwIfSyncCancelled(signal);
    if (attempt) await waitForEvidenceReceipt(500 * attempt, signal);
    try {
      const response = await portableRequest(root, query, {signal}),
        result = await decodeJsonResponse(response, 'Evidence status', decodeEvidenceStatusResponse);
      if (result.stored && result.filename === filename && result.sha256.toLowerCase() === sha256.toLowerCase())
        return {filename: result.filename, path: result.path, sha256: result.sha256};
    } catch (error) {
      if (error instanceof SessionLeaseLostError) throw error;
    }
  }
  return null;
}
export async function reconcilePortablePdfEvidenceWrite(
  root: PortableRoot,
  user: Pick<UserRecord, 'organization' | 'last' | 'first'>,
  kind: string,
  filename: string,
  pdfSha256: string,
  signal?: AbortSignal
) {
  const query = `evidence-pdf-status?organization=${encodeURIComponent(user.organization)}&kind=${encodeURIComponent(kind)}&filename=${encodeURIComponent(filename)}&sha256=${encodeURIComponent(pdfSha256)}`;
  for (let attempt = 0; attempt < 4; attempt++) {
    throwIfSyncCancelled(signal);
    if (attempt) await waitForEvidenceReceipt(500 * attempt, signal);
    try {
      const response = await portableRequest(root, query, {signal}),
        result = await decodeJsonResponse(response, 'PDF evidence status', decodeEvidenceStatusResponse);
      if (result.stored && result.filename === filename && result.pdfSha256?.toLowerCase() === pdfSha256.toLowerCase())
        return {filename: result.filename, path: result.path, sha256: result.sha256};
    } catch (error) {
      if (error instanceof SessionLeaseLostError) throw error;
    }
  }
  return null;
}
/**
 * The item at an index the caller has already shown to be in range (a loop index, or a batch result index checked
 * against the request length). It throws where an out-of-range read would have failed on its first property access.
 */
function itemAt<T>(items: readonly T[], index: number): T {
  const item = items[index];
  if (item === undefined) throw new Error(`Internal error: no item at index ${index} of ${items.length}.`);
  return item;
}
/** A problem reading the chosen file itself (not a PDF, damaged) is reported as an input problem. */
const asInputError = <T>(read: () => T): T => {
  try {
    return read();
  } catch (error) {
    throw new InputError(error instanceof Error ? error.message : String(error));
  }
};
export async function validateManualEvidenceSelection(
  user: Pick<UserRecord, 'organization' | 'last' | 'first' | 'roles' | 'privilegedTypes'>,
  kind: string,
  source: File,
  disabledSaar = false
) {
  if (source.size > evidenceFileLimit) throw new InputError(`${source.name} exceeds the 100 MB file limit.`);
  const bytes = await withOperationTimeout(async () => new Uint8Array(await source.arrayBuffer()), {
      timeoutMs: 120000,
      message: `${source.name} could not be inspected within two minutes.`
    }),
    inspected = asInputError(() => inspectEvidenceBytes(source.name, bytes)),
    canonicalName = manualEvidenceTarget(user, kind, {filename: source.name, pdfName: inspected.pdfName}, disabledSaar);
  if (!canonicalName)
    throw new InputError(
      `Document Renamer could not produce a valid ${kind} filename. Confirm the user name, organization, account type, and a complete evidence date that is not in the future before selecting this file.`
    );
  // An unsigned User Agreement or 8140 Cert Memo is refused as soon as it is chosen, not only when it is stored.
  try {
    await assertDigitalSignature(inspected, source.name, kind);
  } catch (error) {
    throw new InputError(error instanceof Error ? error.message : String(error));
  }
  return {canonicalName, pdfName: inspected.pdfName};
}
export async function storeEvidence(
  root: StorageRoot,
  user: Pick<UserRecord, 'organization' | 'last' | 'first' | 'roles' | 'privilegedTypes'>,
  kind: string,
  source: File,
  signal?: AbortSignal,
  disabledSaar = false
): Promise<StoredEvidenceResult> {
  throwIfSyncCancelled(signal);
  await requireActiveLease(root);
  if (!validOrganizationFolderName(user.organization))
    throw new Error('Select or create a valid organization before storing evidence.');
  if (source.size > evidenceFileLimit) throw new Error(`${source.name} exceeds the 100 MB file limit.`);
  const sourceBytes = await withOperationTimeout(
    async operationSignal => {
      throwIfSyncCancelled(operationSignal);
      return new Uint8Array(await source.arrayBuffer());
    },
    {timeoutMs: 120000, message: `${source.name} could not be read within two minutes.`, signal}
  );
  throwIfSyncCancelled(signal);
  const inspected = inspectEvidenceBytes(source.name, sourceBytes),
    sourcePath = `Organizations/${safeFilePart(user.organization)}/${source.name}`;
  await withOperationTimeout(
    () =>
      validateReadableOrStrictEncryptedEvidence(
        inspected,
        source.name,
        sourcePath,
        '',
        {last: user.last, first: user.first, organization: user.organization, kind},
        {requireSignature: true}
      ),
    {
      timeoutMs: 120000,
      message: `${source.name} PDF validation did not finish within two minutes. The file was not stored.`,
      signal
    }
  );
  throwIfSyncCancelled(signal);
  const canonicalZipName = manualEvidenceTarget(
    user,
    kind,
    {filename: source.name, pdfName: inspected.pdfName},
    disabledSaar
  );
  if (!canonicalZipName)
    throw new Error(
      `Document Renamer could not produce a valid ${kind} filename. Check that the evidence date is not in the future. The file was not stored.`
    );
  const zipName = canonicalZipName,
    entryName = canonicalZipName.replace(/\.zip$/i, ''),
    alreadyCanonical =
      inspected.kind === 'zip' &&
      source.name.toUpperCase() === canonicalZipName.toUpperCase() &&
      inspected.pdfName.toUpperCase() === entryName.toUpperCase(),
    path = evidenceStoragePath(user, kind, zipName);
  if (isPortableRoot(root)) {
    if (alreadyCanonical) {
      const writeBytes = new Uint8Array(sourceBytes.byteLength);
      writeBytes.set(sourceBytes);
      const sha256 = await sha256Bytes(writeBytes),
        query = `evidence?organization=${encodeURIComponent(user.organization)}&kind=${encodeURIComponent(kind)}&filename=${encodeURIComponent(zipName)}`;
      try {
        const response = await portableRequest(root, query, {method: 'POST', body: new Blob([writeBytes]), signal}),
          result = await decodeJsonResponse(response, 'Evidence storage', decodeEvidenceFilenameResponse);
        if (result.filename !== zipName)
          throw new Error('The Windows launcher returned an unexpected stored evidence filename.');
        return {filename: zipName, path, sha256};
      } catch (error) {
        if (!(
          error instanceof PortableRequestTimeoutError ||
          (error instanceof Error && /stopped responding during evidence/i.test(error.message))
        ))
          throw error;
        const reconciled = await reconcilePortableEvidenceWrite(root, user, kind, zipName, sha256, signal);
        if (reconciled) return reconciled;
        throw error;
      }
    }
    const pdfUploadBytes = new Uint8Array(inspected.pdfBytes.byteLength);
    pdfUploadBytes.set(inspected.pdfBytes);
    const pdfSha256 = await sha256Bytes(pdfUploadBytes),
      query = `evidence-pdf?organization=${encodeURIComponent(user.organization)}&kind=${encodeURIComponent(kind)}&filename=${encodeURIComponent(zipName)}`;
    try {
      const response = await portableRequest(root, query, {method: 'POST', body: new Blob([pdfUploadBytes]), signal}),
        result = await decodeJsonResponse(response, 'PDF evidence storage', decodeStoredEvidenceResponse);
      if (result.filename !== zipName)
        throw new Error('The Windows launcher returned an invalid stored evidence receipt.');
      return {filename: result.filename, path: result.path || path, sha256: result.sha256};
    } catch (error) {
      if (!(
        error instanceof PortableRequestTimeoutError ||
        (error instanceof Error && /stopped responding during evidence-pdf/i.test(error.message))
      ))
        throw error;
      const reconciled = await reconcilePortablePdfEvidenceWrite(root, user, kind, zipName, pdfSha256, signal);
      if (reconciled) return reconciled;
      throw error;
    }
  }
  const compressed = alreadyCanonical ? sourceBytes : await zipFiles({[entryName]: inspected.pdfBytes}),
    writeBytes = new Uint8Array(compressed.byteLength);
  writeBytes.set(compressed);
  throwIfSyncCancelled(signal);
  const sha256 = await sha256Bytes(writeBytes),
    evidence = await root.getDirectoryHandle('Organizations', {create: true}),
    organizationDir = await evidence.getDirectoryHandle(safeFilePart(user.organization), {create: true}),
    folder = organizationArtifactStorageFolder(kind, user.organization);
  if (!folder) throw new Error(`No canonical folder is configured for ${kind}.`);
  const documentDir = await organizationDir.getDirectoryHandle(folder, {create: true}),
    out = await documentDir.getFileHandle(zipName, {create: true});
  await withOperationTimeout(
    async operationSignal => {
      const writer = await out.createWritable();
      try {
        await writer.write(writeBytes);
        throwIfSyncCancelled(operationSignal);
        await writer.close();
      } catch (error) {
        await writer.abort().catch(() => undefined);
        throw error;
      }
      const stored = await out.getFile(),
        storedBytes = new Uint8Array(await stored.arrayBuffer());
      throwIfSyncCancelled(operationSignal);
      if (stored.size !== writeBytes.byteLength || (await sha256Bytes(storedBytes)) !== sha256)
        throw new Error('The stored evidence failed its SHA-256 verification.');
    },
    {
      timeoutMs: 120000,
      message: `${kind} storage did not finish within two minutes. Run Sync to reconcile any completed write.`,
      signal
    }
  );
  return {filename: zipName, path, sha256};
}
export async function storeEvidenceArtifact(
  root: StorageRoot,
  user: UserRecord,
  kind: string,
  file: File,
  source: 'Manual Add' | 'Manual Update',
  disabledSaar = false
) {
  const stored = await storeEvidence(root, user, kind, file, undefined, disabledSaar),
    artifact: Artifact = {kind, ...stored, storedAt: new Date().toISOString(), storedBy: currentActor(), source};
  return artifact;
}
export async function relocateUserEvidenceFile(
  root: StorageRoot,
  sourcePath: string,
  sourceRef: EvidenceHandle,
  targetUser: Pick<UserRecord, 'organization'>,
  kind: string,
  targetFilename: string,
  expectedSha256 = '',
  queued?: Set<string>,
  answers?: MoveAnswers
) {
  await requireActiveLease(root);
  const targetPath = evidenceStoragePath(targetUser, kind, targetFilename),
    normalizedSource = scanPathKey(sourcePath),
    normalizedTarget = scanPathKey(targetPath);
  if (normalizedSource === normalizedTarget) return targetPath;
  if (isPortableRoot(root)) {
    answers?.asked();
    const response = await portableRequest(
        root,
        portableRelabelAction(
          sourcePath,
          targetUser.organization,
          kind,
          targetFilename,
          expectedSha256,
          fullRescanRunOpen
        ),
        {method: 'POST'}
      ),
      result = await decodeJsonResponse(
        response,
        'Evidence reassignment',
        decodePathMutationResponse('path', 'Evidence reassignment')
      );
    if (result.queued || result.cancelled || result.local || result.collision || result.missing)
      answers?.answeredWithoutChange();
    if (result.collision)
      throw new Error(
        `The edit would overwrite existing evidence at ${result.existing}. Resolve that file collision before changing this user.`
      );
    if (result.missing) throw new Error('The file is no longer at its recorded location.');
    if (result.queued) queued?.add(result.path);
    return result.path;
  }
  if (isPortableFile(sourceRef)) throw new Error('The selected evidence file does not belong to this browser folder.');
  const organizations = await root.getDirectoryHandle('Organizations', {create: true}),
    organization = await organizations.getDirectoryHandle(safeFilePart(targetUser.organization), {create: true}),
    folder = organizationArtifactStorageFolder(kind, targetUser.organization);
  if (!folder) throw new Error(`No canonical folder is configured for ${kind}.`);
  const directory = await organization.getDirectoryHandle(folder, {create: true});
  if (await browserFileExists(directory, targetFilename))
    throw new Error(
      `The edit would overwrite existing evidence at ${targetPath}. Resolve that file collision before changing this user.`
    );
  const source = await sourceRef.handle.getFile(),
    sourceBytes = new Uint8Array(await source.arrayBuffer()),
    sourceHash = await sha256Bytes(sourceBytes),
    destination = await directory.getFileHandle(targetFilename, {create: true}),
    writer = await destination.createWritable();
  try {
    await writer.write(sourceBytes);
    await writer.close();
    const storedBytes = new Uint8Array(await (await destination.getFile()).arrayBuffer());
    if ((await sha256Bytes(storedBytes)) !== sourceHash)
      throw new Error('The relabeled evidence failed its SHA-256 integrity check.');
    await sourceRef.parent.removeEntry(sourceRef.name);
  } catch (error) {
    await writer.abort().catch(() => undefined);
    await directory.removeEntry(targetFilename).catch(() => undefined);
    throw error;
  }
  return targetPath;
}
/**
 * queued, which only Apply gives, receives the new path of each file whose relabel the launcher left for the next
 * Commit. For Apply no error is thrown: a file that was refused stays in the Sync review.
 */
export async function relabelUserArtifacts(
  root: StorageRoot,
  previous: UserRecord,
  next: UserRecord,
  queued?: Set<string>,
  answers?: MoveAnswers
) {
  return relabelArtifactsForUserIdentity(
    previous,
    next,
    artifact => artifactEvidenceReference(root, previous, artifact),
    (artifact, filename, located) =>
      relocateUserEvidenceFile(
        root,
        located.path,
        located.ref,
        next,
        artifact.kind,
        filename,
        artifact.sha256,
        queued,
        answers
      ),
    queued && (() => false)
  );
}
/**
 * A matched document that Apply renamed for its user and does not record, as the user has one as new or newer. When its
 * rename waits for Commit (queued), the launcher is told, so Commit renames the file with no record of it.
 */
export async function leaveRelabelUnrecorded(
  root: StorageRoot,
  artifact: Artifact,
  user: Pick<UserRecord, 'organization'>,
  queued: Set<string>
) {
  if (!isPortableRoot(root) || !artifact.path || !queued.has(artifact.path)) return;
  const response = await portableRequest(
    root,
    portableRelabelAction(
      artifact.path,
      user.organization,
      artifact.kind,
      artifact.filename,
      artifact.sha256 ?? '',
      fullRescanRunOpen,
      true
    ),
    {method: 'POST'}
  );
  await decodeJsonResponse(
    response,
    'Evidence reassignment',
    decodePathMutationResponse('path', 'Evidence reassignment')
  );
}
export async function ensureBrowserOrganizationDocumentFolders(
  directory: FileSystemDirectoryHandle,
  organization: string
) {
  await directory.getDirectoryHandle(`${safeFilePart(organization, 80)} Complete`, {create: true});
  for (const kind of artifactKinds) {
    const folder = organizationArtifactStorageFolder(kind, organization);
    if (folder) await directory.getDirectoryHandle(folder, {create: true});
  }
}
export async function organizationFolderNames(root: StorageRoot, recordedOrganizations: string[] = []) {
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, 'organizations');
    return decodeJsonResponse(response, 'Organization listing', decodeOrganizationList);
  }
  return Array.from(new Set(recordedOrganizations.filter(validOrganizationFolderName))).sort((a, b) =>
    a.localeCompare(b)
  );
}
export async function createOrganizationFolder(root: StorageRoot, name: string) {
  const organization = oneLine(name);
  if (!validOrganizationFolderName(organization))
    throw new Error('Enter a unique organization name that is not a document type or reserved storage folder.');
  await requireActiveLease(root);
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, `organizations?name=${encodeURIComponent(organization)}`, {
        method: 'POST'
      }),
      result = await decodeJsonResponse(response, 'Organization creation', decodeOrganizationResponse);
    return result.organization;
  }
  const directory = await root.getDirectoryHandle('Organizations', {create: true}),
    organizationDirectory = await directory.getDirectoryHandle(organization, {create: true});
  await ensureBrowserOrganizationDocumentFolders(organizationDirectory, organization);
  return organization;
}
export function managedEvidenceDirectory(name: string) {
  const value = name.trim().toLowerCase();
  return (
    [
      'system',
      'template',
      'error reports',
      'audit logs',
      'backup',
      'archive review',
      'rework',
      'reports',
      'sync journals',
      'storage transactions'
    ].includes(value) ||
    value.endsWith(' rework') ||
    value.endsWith(' archive') ||
    newSaarsDirectory(value)
  );
}
export function insideOrganizationRework(path: string) {
  return hasReworkMarker(path);
}
export function insideOrganizationIncoming(path: string) {
  return path.replaceAll('\\', '/').split('/').slice(0, -1).some(organizationIncomingDirectory);
}
export function insideActiveOrganizationFolder(path: string, rootFallback: string) {
  const location = organizationStorageLocation(path, rootFallback);
  return (
    !!location.relativeDirectory &&
    validOrganizationFolderName(location.organization) &&
    !insideOrganizationRework(path) &&
    !insideArchiveTree(path)
  );
}
export function permanentSaarArchiveDirectory(name: string) {
  const value = name.trim().toLowerCase();
  return value === 'saar archive' || value.endsWith(' saar archive');
}
export function insidePermanentSaarArchive(path: string) {
  return path.replaceAll('\\', '/').split('/').some(permanentSaarArchiveDirectory);
}
export async function browserPermanentSaarArchiveDirectory(root: FileSystemDirectoryHandle, path: string) {
  const location = organizationCleanupDirectory(path, root.name, 'Archive'),
    folder = `${safeFilePart(location.organization, 60)} SAAR Archive`;
  let organizationDirectory = root;
  for (const segment of location.relativeDirectory.split('/').filter(Boolean))
    organizationDirectory = await organizationDirectory.getDirectoryHandle(segment);
  return {
    directory: await organizationDirectory.getDirectoryHandle(folder, {create: true}),
    path: [location.relativeDirectory, folder].filter(Boolean).join('/')
  };
}
let fullRescanRunOpen = false;
/**
 * page.tsx opens a Full Rescan run for its scan and for the Clean Up and Apply that follow it. The launcher queues the
 * archives, relabels, organizes, renames and reworks of a run for the next Commit, as outside one. The flag tells it to
 * hold the moves of recorded files while the run's review is open, and to look for a taken name on the system folder
 * (portable-launcher/PortableShareMovesRun.cs).
 */
export function setFullRescanRun(open: boolean) {
  fullRescanRunOpen = open;
}
export async function archiveEvidence(
  root: StorageRoot,
  candidate: ArchiveCandidate,
  signal?: AbortSignal,
  allowReworkSource = false,
  answers?: MoveAnswers
) {
  return (await archiveEvidenceResult(root, candidate, signal, allowReworkSource, answers)).path;
}
/** As archiveEvidence, and queued says the launcher left the move of a committed file for the next Commit. */
export async function archiveEvidenceResult(
  root: StorageRoot,
  candidate: ArchiveCandidate,
  signal?: AbortSignal,
  allowReworkSource = false,
  answers?: MoveAnswers
): Promise<{path: string; queued: boolean}> {
  throwIfSyncCancelled(signal);
  await requireActiveLease(root);
  if (isPortableRoot(root)) {
    answers?.asked();
    const response = await portableRequest(
      root,
      portableArchiveAction(
        candidate.path,
        candidate.archiveFilename,
        allowReworkSource,
        candidate.sha256,
        fullRescanRunOpen,
        candidate.dropFromRecords
      ),
      {method: 'POST', signal}
    );
    const result = await decodeJsonResponse(response, 'Evidence archive', decodeArchiveResult);
    if (result.queued || result.local) answers?.answeredWithoutChange();
    return result;
  }
  if (isPortableFile(candidate.ref))
    throw new Error('The selected archive file does not belong to this browser folder.');
  const permanentSaar = filenameMatchesKind(candidate.filename, 'SAAR'),
    bucket =
      archiveRetentionDisposition(candidate.filename) === 'Superseded'
        ? 'Superseded'
        : new Date().toISOString().slice(0, 10);
  let destinationDirectory: FileSystemDirectoryHandle, archivePath: string;
  if (permanentSaar) {
    const archive = await browserPermanentSaarArchiveDirectory(root, candidate.path);
    destinationDirectory = archive.directory;
    archivePath = archive.path;
  } else {
    const archive = await browserCleanupDirectory(root, candidate.path, 'Archive');
    destinationDirectory = await archive.directory.getDirectoryHandle(bucket, {create: true});
    archivePath = `${archive.location.path}/${bucket}`;
  }
  const requestedName = candidate.archiveFilename ?? candidate.filename,
    safeName = safeFilePart(requestedName, 180),
    sourceExtension = candidate.filename.toLowerCase().endsWith('.pdf.zip')
      ? '.pdf.zip'
      : candidate.filename.slice(candidate.filename.lastIndexOf('.')).toLowerCase();
  if (!safeName.toLowerCase().endsWith(sourceExtension))
    throw new Error('The archive filename must preserve the evidence extension.');
  const dot = safeName.toLowerCase().endsWith('.pdf.zip') ? safeName.length - 8 : safeName.lastIndexOf('.'),
    stem = dot > 0 ? safeName.slice(0, dot) : safeName,
    extension = dot > 0 ? safeName.slice(dot) : '';
  let target = safeName;
  for (let index = 1; await browserFileExists(destinationDirectory, target); index++)
    target = `${stem}_${index}${extension}`;
  throwIfSyncCancelled(signal);
  const source = await candidate.ref.handle.getFile(),
    sourceBytes = new Uint8Array(await source.arrayBuffer());
  throwIfSyncCancelled(signal);
  const sourceHash = await sha256Bytes(sourceBytes),
    destination = await destinationDirectory.getFileHandle(target, {create: true}),
    writer = await destination.createWritable();
  await writer.write(sourceBytes);
  throwIfSyncCancelled(signal);
  await writer.close();
  try {
    const written = new Uint8Array(await (await destination.getFile()).arrayBuffer());
    throwIfSyncCancelled(signal);
    if ((await sha256Bytes(written)) !== sourceHash) throw new Error('The archived copy failed SHA-256 verification.');
    await candidate.ref.parent.removeEntry(candidate.ref.name);
  } catch (error) {
    await destinationDirectory.removeEntry(target).catch(() => undefined);
    throw error;
  }
  return {path: `${archivePath}/${target}`, queued: false};
}
export async function artifactEvidenceReference(root: StorageRoot, user: UserRecord, artifact: Artifact) {
  const legacyFallback = `User Evidence/${safeFilePart(user.organization)}/${safeFilePart(user.last)}_${safeFilePart(user.first)}/${artifact.filename}`,
    path = (artifact.path || legacyFallback).replaceAll('\\', '/'),
    segments = path.split('/').filter(Boolean),
    name = segments.at(-1);
  if (
    !validManifestArtifactPath(path) ||
    name === undefined ||
    segments.some(segment => segment === '.' || segment === '..')
  )
    throw new Error(`The stored path for ${artifact.filename} is invalid.`);
  if (isPortableRoot(root)) {
    const ref: PortableFileRef = {kind: 'portable', systemId: root.systemId, path, name};
    return {path, ref};
  }
  let parent = root;
  for (const segment of segments.slice(0, -1)) parent = await parent.getDirectoryHandle(segment);
  const handle = await parent.getFileHandle(name),
    ref: BrowserFileRef = {kind: 'browser', path, name, parent, handle};
  return {path, ref};
}
export async function restoreDisabledSaarForReactivation(root: StorageRoot, user: UserRecord, answers?: MoveAnswers) {
  // Kept `!`: the filter only passes filenames parseDate accepts; tests/manual-evidence-storage.test.ts pins this comparator.
  const candidate = user.artifacts
    .filter(
      artifact =>
        canonicalArtifactKind(artifact.kind) === 'SAAR' &&
        disabledSaarFilename(artifact.filename) &&
        !!parseDate(artifact.filename)
    )
    .sort((left, right) => parseDate(right.filename)!.getTime() - parseDate(left.filename)!.getTime())[0];
  if (!candidate)
    return {
      error:
        'No dated disabled SAAR is associated with this user record. Upload a newer active SAAR or retain the documented re-enable override.'
    };
  const own = saarLabelFromFilename(candidate.filename),
    role = own?.role ?? (user.roles.includes('Privileged') ? 'PRIV' : 'GEN'),
    filename = canonicalManualEvidenceFilename({
      filename: candidate.filename,
      kind: 'SAAR',
      last: user.last,
      first: user.first,
      organization: user.organization,
      role,
      privilegedType: own ? own.privilegedType : user.privilegedTypes[0]
    });
  if (!filename)
    return {
      error: `${candidate.filename}: The archived disabled SAAR could not be converted to the active filename standard.`
    };
  try {
    const located = await artifactEvidenceReference(root, user, candidate),
      target = preserveEvidenceExtension(located.path, filename),
      path = await withStorageMutationTimeout(`Restoring disabled SAAR ${candidate.filename}`, () =>
        relocateUserEvidenceFile(root, located.path, located.ref, user, 'SAAR', target, '', undefined, answers)
      );
    return {
      artifact: {
        ...candidate,
        filename: target,
        path,
        storedAt: new Date().toISOString(),
        storedBy: currentActor(),
        source: 'Manual Update' as const
      },
      source: located.path,
      destination: path
    };
  } catch (error) {
    if (stopsQueuedMoves(error)) throw error;
    return {
      error: `${candidate.filename}: ${errorDetail(error, 'The disabled SAAR could not be restored to the active SAAR folder.')}`
    };
  }
}
export async function archiveAllUserEvidence(
  root: StorageRoot,
  user: UserRecord,
  systemUsers: UserRecord[],
  scanEvidence: (
    root: StorageRoot,
    onProgress?: (processed: number, total?: number, filename?: string) => void
  ) => Promise<DeleteEvidenceScanResult>,
  onProgress?: (processed: number, total?: number, filename?: string) => void,
  answers?: MoveAnswers
) {
  const ownershipUsers: DeletionEvidenceUser[] = systemUsers,
    deletingUser: DeletionEvidenceUser = user,
    scanned = await scanEvidence(root, (processed, total) => onProgress?.(processed, total)),
    sources = [
      ...scanned.evidence,
      ...scanned.rejected.flatMap(item =>
        item.path && item.ref && acceptsEvidenceExtension(item.filename)
          ? [{id: item.path, path: item.path, filename: item.filename, ref: item.ref}]
          : []
      )
    ],
    ambiguousScope = hasActiveDuplicateEvidenceScope(deletingUser, ownershipUsers),
    matching = distinctByPath(
      sources.filter(
        item =>
          !insideArchiveTree(item.path) &&
          !ambiguousScope &&
          artifactKinds.some(kind => filenameMatchesKind(item.filename, kind)) &&
          evidenceBelongsToUserArchiveScope(
            {
              filename: item.filename,
              folderOrganization: organizationFromFolderPath(item.path, root.name, identityFromFilename(item.filename))
            },
            user
          ) &&
          !activeUserProtectsEvidenceFromDeletion(
            {
              filename: item.filename,
              path: item.path,
              kind: artifactKinds.find(kind => filenameMatchesKind(item.filename, kind))
            },
            deletingUser,
            ownershipUsers
          )
      )
    ),
    knownPaths = new Set(matching.map(item => scanPathKey(item.path))),
    errors: string[] = [],
    missingErrors: string[] = [],
    blockingErrors: string[] = [],
    portableExistenceChecks = new Map<string, Promise<boolean>>(),
    loadPortableExistence = isPortableRoot(root)
      ? async (path: string) =>
          decodeJsonResponse(
            await portableRequest(root, `evidence-exists?path=${encodeURIComponent(path)}`),
            'Archived evidence verification',
            decodeEvidenceExistsResponse
          )
      : undefined;
  const recordArchiveError = (filename: string, error: unknown, fallback: string) => {
    const message = `${filename}: ${errorDetail(error, fallback)}`;
    errors.push(message);
    (isMissingEvidenceError(error) ? missingErrors : blockingErrors).push(message);
  };
  // The recorded hashes go with the archive requests, so the launcher reads nothing from the system folder for them.
  const recordedHashes = new Map<string, string>();
  for (const artifact of user.artifacts) {
    try {
      const located = await artifactEvidenceReference(root, user, artifact);
      if (artifact.sha256) recordedHashes.set(scanPathKey(located.path), artifact.sha256);
      if (insideArchiveTree(located.path)) {
        if (loadPortableExistence)
          await verifyArchivedEvidenceExists(located.path, loadPortableExistence, portableExistenceChecks);
        continue;
      }
      if (
        activeUserProtectsEvidenceFromDeletion(
          {filename: artifact.filename, path: located.path, kind: artifact.kind},
          deletingUser,
          ownershipUsers
        )
      )
        continue;
      if (!knownPaths.has(scanPathKey(located.path))) {
        matching.push({id: located.path, path: located.path, filename: artifact.filename, ref: located.ref});
        knownPaths.add(scanPathKey(located.path));
      }
    } catch (error) {
      recordArchiveError(artifact.filename, error, 'The recorded evidence could not be located for archiving.');
    }
  }
  const moved: {source: string; destination: string}[] = [];
  let processed = 0;
  for (const item of matching) {
    const kind = artifactKinds.find(value => filenameMatchesKind(item.filename, value)) ?? 'Associated Evidence';
    try {
      const destination = await withStorageMutationTimeout(`Archiving ${item.filename}`, signal =>
        archiveEvidence(
          root,
          {
            id: `delete:${user.id}:${item.path}`,
            userId: user.id,
            kind,
            filename: item.filename,
            path: item.path,
            currentFilename: item.filename,
            sha256: recordedHashes.get(scanPathKey(item.path)),
            ref: item.ref
          },
          signal,
          false,
          answers
        )
      );
      moved.push({source: item.path, destination});
    } catch (error) {
      if (stopsQueuedMoves(error)) throw error;
      recordArchiveError(item.filename, error, 'The associated evidence could not be archived.');
    } finally {
      processed++;
      onProgress?.(processed, matching.length, item.filename);
    }
  }
  return {moved, errors, missingErrors, blockingErrors, scanned: scanned.scanned};
}
export function archivedCollisionNameMatches(expected: string, actual: string, allowSuffix: boolean) {
  if (expected.toUpperCase() === actual.toUpperCase()) return true;
  if (!allowSuffix) return false;
  const extension = expected.toLowerCase().endsWith('.pdf.zip')
      ? expected.slice(-8)
      : expected.slice(expected.lastIndexOf('.')),
    stem = expected.slice(0, -extension.length);
  if (!actual.toLowerCase().endsWith(extension.toLowerCase())) return false;
  return new RegExp(`^${stem.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}_\\d+$`, 'i').test(
    actual.slice(0, -extension.length)
  );
}
export async function browserArchiveEvidence(
  root: FileSystemDirectoryHandle,
  organization: string,
  signal?: AbortSignal
) {
  const scope = await browserOrganizationScope(root, organization),
    pending: {directory: FileSystemDirectoryHandle; path: string; depth: number}[] = [];
  for await (const [name, entry] of directoryEntries(scope.directory))
    if (entry.kind === 'directory' && name.trim().toLowerCase().endsWith(' archive'))
      pending.push({directory: entry, path: `${scope.path}/${name}`, depth: 0});
  const result: ScannedEvidence[] = [];
  for (let current = pending.pop(); current; current = pending.pop()) {
    throwIfSyncCancelled(signal);
    if (current.depth > 25) throw new Error(`${organization} Archive exceeds the folder nesting limit.`);
    for await (const [name, entry] of directoryEntries(current.directory)) {
      throwIfSyncCancelled(signal);
      const path = `${current.path}/${name}`;
      if (entry.kind === 'directory') {
        pending.push({directory: entry, path, depth: current.depth + 1});
        continue;
      }
      if (!acceptsEvidenceExtension(name)) continue;
      if (result.length >= 100000) throw new Error(`${organization} Archive exceeds the file recovery limit.`);
      result.push({
        id: path,
        path,
        filename: name,
        ref: {kind: 'browser', path, name, parent: current.directory, handle: entry}
      });
    }
  }
  return result;
}
export async function restoreActiveArchivedEvidence(
  root: StorageRoot,
  sourceUsers: UserRecord[],
  signal?: AbortSignal,
  organization?: string
): Promise<{users: UserRecord[]; result: ActiveEvidenceRecovery}> {
  const eligible = sourceUsers
    .filter(user => !user.disabled && (!organization || user.organization.toUpperCase() === organization.toUpperCase()))
    .flatMap(user =>
      user.artifacts.map(artifact => ({
        userId: user.id,
        organization: user.organization,
        kind: canonicalArtifactKind(artifact.kind),
        filename: artifact.filename,
        sha256: artifact.sha256,
        path: artifact.path
      }))
    );
  if (!eligible.length) return {users: sourceUsers, result: {restored: [], errors: [], checked: 0}};
  let result: ActiveEvidenceRecovery;
  if (isPortableRoot(root)) {
    try {
      const response = await portableRequest(root, 'restore-active', {
        method: 'POST',
        headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({items: eligible, ...(organization ? {organization} : {})}),
        signal
      });
      result = await decodeJsonResponse(
        response,
        'Active evidence recovery',
        decodeActiveEvidenceRecoveryResponse,
        launcherSerializerByteLimit
      );
    } catch (error) {
      throwIfSyncCancelled(signal);
      // Without this step a Full Rescan would look complete although no archived file was brought back.
      if (stopsQueuedMoves(error)) throw error;
      result = {
        restored: [],
        errors: [
          {
            userId: '',
            filename: 'Archive Recovery Scan',
            message: errorDetail(
              error,
              'The Archive recovery scan could not be completed. Sync continued. The next Full Rescan checks the Archive folders again.'
            )
          }
        ],
        checked: eligible.length
      };
    }
  } else {
    const restored: ActiveEvidenceRecovery['restored'] = [],
      errors: ActiveEvidenceRecovery['errors'] = [],
      archiveCache = new Map<string, ScannedEvidence[]>();
    for (const item of eligible) {
      throwIfSyncCancelled(signal);
      try {
        if (
          item.path &&
          !item.path
            .replaceAll('\\', '/')
            .split('/')
            .slice(0, -1)
            .some(part => part.toLowerCase().endsWith(' archive'))
        ) {
          try {
            const owner = sourceUsers.find(user => user.id === item.userId);
            // The item came from this user's own artifacts above, so the owner is always found.
            if (!owner) throw new Error('The active evidence owner was not found.');
            const located = await artifactEvidenceReference(root, owner, item),
              file = await evidenceFile(located.ref, signal);
            if (file.size >= 0) {
              restored.push({...item, source: located.path, path: located.path, alreadyActive: true});
              continue;
            }
          } catch {}
        }
        let archived = archiveCache.get(item.organization);
        if (!archived) {
          archived = await browserArchiveEvidence(root, item.organization, signal);
          archiveCache.set(item.organization, archived);
        }
        const nameMatches = archived.filter(candidate =>
            archivedCollisionNameMatches(item.filename, candidate.filename, !!item.sha256)
          ),
          verified: ScannedEvidence[] = [];
        for (const candidate of nameMatches) {
          if (
            !item.sha256 ||
            (await hashEvidenceContainer(candidate.ref, candidate.filename, signal)) === item.sha256.toLowerCase()
          )
            verified.push(candidate);
        }
        const [candidate] = verified;
        if (candidate === undefined) continue;
        if (verified.length > 1)
          throw new Error(
            'More than one archived file matches this active evidence association. Resolve the duplicate in Clean Up before recovery.'
          );
        const scope = await browserOrganizationScope(root, item.organization),
          folder = organizationArtifactStorageFolder(item.kind, item.organization);
        if (!folder) throw new Error('The associated evidence document type is invalid.');
        const directory = await scope.directory.getDirectoryHandle(folder, {create: true}),
          targetPath = `${scope.path}/${folder}/${item.filename}`,
          source = await evidenceFile(candidate.ref, signal),
          sourceBytes = new Uint8Array(await source.arrayBuffer()),
          sourceHash = await sha256Bytes(sourceBytes);
        if (await browserFileExists(directory, item.filename)) {
          const existing = await directory.getFileHandle(item.filename),
            existingBytes = new Uint8Array(await (await existing.getFile()).arrayBuffer());
          if ((await sha256Bytes(existingBytes)) !== sourceHash)
            throw new Error(
              'The active document-type folder already contains a different file with this associated filename.'
            );
          restored.push({...item, source: candidate.path, path: targetPath, alreadyActive: true});
          continue;
        }
        const destination = await directory.getFileHandle(item.filename, {create: true}),
          writer = await destination.createWritable();
        try {
          await writer.write(sourceBytes);
          await writer.close();
          const written = new Uint8Array(await (await destination.getFile()).arrayBuffer());
          if ((await sha256Bytes(written)) !== sourceHash)
            throw new Error('The restored active evidence failed its SHA-256 integrity check.');
          if (isPortableFile(candidate.ref))
            throw new Error('The selected Archive file does not belong to this browser folder.');
          await candidate.ref.parent.removeEntry(candidate.ref.name);
          restored.push({...item, source: candidate.path, path: targetPath});
        } catch (error) {
          await writer.abort().catch(() => undefined);
          await directory.removeEntry(item.filename).catch(() => undefined);
          throw error;
        }
      } catch (error) {
        if (error instanceof SessionLeaseLostError) throw error;
        errors.push({
          userId: item.userId,
          filename: item.filename,
          message: errorDetail(error, 'Active evidence recovery failed.')
        });
      }
    }
    result = {restored, errors, checked: eligible.length};
  }
  const pathByAssociation = new Map(
      result.restored.map(item => [
        `${item.userId}\0${canonicalArtifactKind(item.kind)}\0${item.filename.toUpperCase()}`,
        item.path
      ])
    ),
    users = sourceUsers.map(user => ({
      ...user,
      artifacts: user.artifacts.map(artifact => {
        const path = pathByAssociation.get(
          `${user.id}\0${canonicalArtifactKind(artifact.kind)}\0${artifact.filename.toUpperCase()}`
        );
        return path ? {...artifact, path} : artifact;
      })
    }));
  return {users, result};
}
export async function moveEvidenceToRework(root: StorageRoot, candidate: ReworkCandidate, signal?: AbortSignal) {
  throwIfSyncCancelled(signal);
  await requireActiveLease(root);
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, portableReworkAction(candidate.path, fullRescanRunOpen), {
        method: 'POST',
        signal
      }),
      result = await decodeJsonResponse(
        response,
        'Evidence rework',
        decodePathMutationResponse('reworked', 'Evidence rework')
      );
    return result.path;
  }
  const ref = candidate.ref;
  if (isPortableFile(ref)) throw new Error('The selected correction file does not belong to this browser folder.');
  return moveEvidenceToReworkInBrowser(root, {...candidate, ref}, signal);
}
export function browserRootControlFilename(name: string) {
  return [
    name === leaseFile,
    name === 'tracker-active-session.json',
    name === 'information-system-user-tracker.json',
    name === syncIndexFilename,
    name === syncIndexChecksumFilename,
    name === renamerQueueFilename
  ].some(Boolean);
}
export type ReworkRetentionResult = {
  moved: {
    source: string;
    archived: string;
    bucket: string;
    evidenceDate: string;
    /** The system folder did not change: the file moves at Commit, or its PDF is in the local copy. */
    queued?: boolean | undefined;
  }[];
  compressed: {source: string; compressed: string}[];
  deleted: {source: string; sha256: string; reason: string; auditRecorded?: boolean | undefined}[];
  preserved: {source: string; sha256: string; reason: string; auditRecorded?: boolean | undefined}[];
  errors: {path: string; message: string}[];
  scanned: number;
  skippedSaar: number;
  current: number;
  undated: number;
  dailyFullSweep?: boolean | undefined;
  unchangedSkipped?: number | undefined;
};
export async function browserOrganizationScope(root: FileSystemDirectoryHandle, organization: string) {
  if (!validOrganizationFolderName(organization)) throw new Error('The targeted organization name is invalid.');
  const organizations = await root.getDirectoryHandle('Organizations'),
    directory = await organizations.getDirectoryHandle(organization);
  return {directory, path: `Organizations/${organization}`};
}
export async function processReworkRetention(
  root: StorageRoot,
  signal: AbortSignal,
  forceFull = false,
  organization?: string,
  legacyImport = false
): Promise<ReworkRetentionResult> {
  await requireActiveLease(root);
  throwIfSyncCancelled(signal);
  if (isPortableRoot(root)) {
    const query = `rework-retention?rules=${encodeURIComponent(evidenceValidationCacheVersion)}&full=${forceFull ? '1' : '0'}&legacy=${legacyImport ? '1' : '0'}${organization ? `&organization=${encodeURIComponent(organization)}` : ''}`,
      response = await portableRequest(root, query, {method: 'POST', signal});
    return decodeJsonResponse(
      response,
      'Archive preflight',
      decodeReworkRetentionResponse,
      launcherSerializerByteLimit
    );
  }
  const fastDaily = !forceFull && !legacyImport,
    scope = organization ? await browserOrganizationScope(root, organization) : {directory: root, path: ''},
    result: ReworkRetentionResult = {
      moved: [],
      compressed: [],
      deleted: [],
      preserved: [],
      errors: [],
      scanned: 0,
      skippedSaar: 0,
      current: 0,
      undated: 0
    },
    pending: {
      directory: FileSystemDirectoryHandle;
      path: string;
      depth: number;
      insideRework: boolean;
      insideIncoming: boolean;
      insideArchive: boolean;
      insideSaarArchive: boolean;
    }[] = [
      {
        directory: scope.directory,
        path: scope.path,
        depth: 0,
        insideRework: false,
        insideIncoming: false,
        insideArchive: false,
        insideSaarArchive: false
      }
    ];
  for (let current = pending.pop(); current; current = pending.pop()) {
    throwIfSyncCancelled(signal);
    if (current.depth > 25) {
      result.errors.push({path: current.path, message: 'Folder nesting limit exceeded during the Archive preflight.'});
      continue;
    }
    try {
      for await (const [name, entry] of directoryEntries(current.directory)) {
        throwIfSyncCancelled(signal);
        const originalPath = current.path ? `${current.path}/${name}` : name;
        if (entry.kind === 'directory') {
          const normalized = name.trim().toLowerCase(),
            isRework = normalized === 'rework' || normalized.endsWith(' rework'),
            isIncoming = organizationIncomingDirectory(name),
            isArtifact = organizationArtifactDirectory(name),
            isSaarArchive = normalized.endsWith(' saar archive'),
            isArchive = normalized.endsWith(' archive');
          if (current.insideArchive || isArchive) {
            if (!fastDaily)
              pending.push({
                directory: entry,
                path: originalPath,
                depth: current.depth + 1,
                insideRework: false,
                insideIncoming: false,
                insideArchive: true,
                insideSaarArchive: current.insideSaarArchive || isSaarArchive
              });
          } else if (isRework) continue;
          else if (current.insideIncoming || isIncoming)
            pending.push({
              directory: entry,
              path: originalPath,
              depth: current.depth + 1,
              insideRework: false,
              insideIncoming: true,
              insideArchive: false,
              insideSaarArchive: false
            });
          else if (!managedEvidenceDirectory(name) && !isArtifact)
            pending.push({
              directory: entry,
              path: originalPath,
              depth: current.depth + 1,
              insideRework: false,
              insideIncoming: false,
              insideArchive: false,
              insideSaarArchive: false
            });
          continue;
        }
        if (fastDaily && !current.insideRework && !current.insideIncoming) continue;
        if (operatorMarkedIncomplete(name)) {
          result.scanned++;
          try {
            const file = await entry.getFile(),
              bytes = new Uint8Array(await file.arrayBuffer()),
              sha256 = await sha256Bytes(bytes);
            throwIfSyncCancelled(signal);
            result.preserved.push({
              source: originalPath,
              sha256,
              reason: 'Operator-marked Incomplete evidence preserved for manual review'
            });
          } catch (error) {
            throwIfSyncCancelled(signal);
            result.errors.push({
              path: originalPath,
              message: errorDetail(
                error,
                'The operator-marked Incomplete file could not be recorded for manual review.'
              )
            });
          }
          continue;
        }
        if (!acceptsEvidenceExtension(name)) {
          if (
            current.insideArchive ||
            current.insideRework ||
            hasReworkMarker(name) ||
            (current.depth === 0 && browserRootControlFilename(name))
          )
            continue;
          result.scanned++;
          const ref: BrowserFileRef = {
            kind: 'browser',
            path: originalPath,
            name,
            parent: current.directory,
            handle: entry
          };
          try {
            const reworked = await withStorageMutationTimeout(
              `Marking unaccepted file ${name} REWORK`,
              () => moveUnacceptedFileToRework(root, originalPath, ref),
              signal
            );
            result.moved.push({
              source: originalPath,
              archived: reworked,
              bucket: 'Unaccepted File Format',
              evidenceDate: 'Not Applicable'
            });
          } catch (error) {
            throwIfSyncCancelled(signal);
            result.errors.push({
              path: originalPath,
              message: errorDetail(error, 'The unaccepted file could not be marked REWORK.')
            });
          }
          continue;
        }
        result.scanned++;
        const path = originalPath,
          filename = name,
          ref: BrowserFileRef = {
            kind: 'browser',
            path,
            name,
            parent: current.directory,
            handle: entry
          };
        const saar = filenameMatchesKind(filename, 'SAAR'),
          disabledSaar = disabledSaarFilename(filename),
          archivedSaar = current.insideArchive && !current.insideSaarArchive && saar,
          insideSuperseded =
            current.insideArchive && current.path.split('/').some(segment => segment.toLowerCase() === 'superseded'),
          datedArchiveRepair =
            insideSuperseded && !saar && !!parseDate(filename) && archiveRetentionDisposition(filename) === 'Archive';
        if (current.insideSaarArchive) continue;
        if (current.insideArchive && !archivedSaar && !datedArchiveRepair) continue;
        if (!current.insideArchive && saar && !disabledSaar) {
          result.skippedSaar++;
          continue;
        }
        if (!archivedSaar && !disabledSaar && !datedArchiveRepair) {
          if (parseDate(filename)) result.current++;
          else result.undated++;
          continue;
        }
        try {
          const archived = await withStorageMutationTimeout(
              `Archiving ${filename}`,
              operationSignal =>
                archiveEvidence(
                  root,
                  {
                    id: `retention-preflight:${path}`,
                    userId: '',
                    kind: saar ? 'SAAR' : '',
                    filename,
                    path,
                    currentFilename: '',
                    ref
                  },
                  operationSignal
                ),
              signal
            ),
            evidenceDate = parseDate(filename),
            bucket = archivedSaar || disabledSaar ? 'Permanent SAAR' : 'Recovered From Superseded';
          result.moved.push({
            source: path,
            archived,
            bucket,
            evidenceDate:
              evidenceDate?.toISOString().slice(0, 10) ?? (saar ? 'Permanent SAAR' : 'Recognized Filename Year')
          });
        } catch (error) {
          throwIfSyncCancelled(signal);
          result.errors.push({
            path,
            message: errorDetail(error, 'The Archive preflight could not move this evidence.')
          });
        }
      }
    } catch (error) {
      throwIfSyncCancelled(signal);
      result.errors.push({
        path: current.path,
        message: errorDetail(error, 'The Archive preflight could not inspect this folder.')
      });
    }
  }
  return result;
}
/** queued: the launcher left the move of a file on the system folder for the next Commit and changed only local data. */
export type EvidenceRenameResult = {
  path: string;
  collisionPath?: string | undefined;
  ref?: EvidenceHandle | undefined;
  queued?: boolean | undefined;
  /** A waiting move was cancelled: the file never left this path on the system folder. */
  cancelled?: boolean | undefined;
  /** A queued rename of a file no record names: Commit applies it without one. */
  unrecorded?: boolean | undefined;
  /** The hashes of the file whose move waits, by which its own records are told from another Document's. */
  hashes?: string[] | undefined;
};
export function applyEvidenceRename(candidate: ScannedEvidence, result: EvidenceRenameResult) {
  if (result.collisionPath) return;
  const filename = result.path.split('/').pop() ?? candidate.filename,
    ref =
      result.ref ??
      (isPortableFile(candidate.ref) ? {...candidate.ref, path: result.path, name: filename} : candidate.ref);
  candidate.id = result.path;
  candidate.path = result.path;
  candidate.filename = filename;
  candidate.ref = ref;
}
export async function organizeEvidence(
  root: StorageRoot,
  candidate: ScannedEvidence,
  folder: string
): Promise<EvidenceRenameResult> {
  await requireActiveLease(root);
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, portableOrganizeAction(candidate.path, folder, fullRescanRunOpen), {
        method: 'POST'
      }),
      result = await decodeJsonResponse(
        response,
        'Evidence organization',
        decodePathMutationResponse('organized', 'Evidence organization')
      );
    return {
      path: result.path,
      collisionPath: result.collision ? result.existing : undefined,
      queued: result.queued,
      cancelled: result.cancelled,
      hashes: result.sha256,
      ref: result.collision
        ? undefined
        : {
            kind: 'portable',
            systemId: root.systemId,
            path: result.path,
            name: result.path.split('/').pop() ?? candidate.filename
          }
    };
  }
  if (isPortableFile(candidate.ref))
    throw new Error('The selected evidence file does not belong to this browser folder.');
  const location = organizationCleanupDirectory(candidate.path, root.name, 'Archive'),
    canonicalFolder = organizationArtifactStorageFolder(folder, location.organization);
  if (!canonicalFolder) throw new Error('The evidence document-type folder is invalid.');
  if (
    candidate.path.replaceAll('\\', '/').split('/').slice(0, -1).at(-1)?.toUpperCase() === canonicalFolder.toUpperCase()
  )
    return {path: candidate.path, ref: candidate.ref};
  let organizationDirectory = root;
  for (const segment of location.relativeDirectory.split('/').filter(Boolean))
    organizationDirectory = await organizationDirectory.getDirectoryHandle(segment);
  const directory = await organizationDirectory.getDirectoryHandle(canonicalFolder, {create: true}),
    target = candidate.ref.name,
    targetPath = [location.relativeDirectory, canonicalFolder, target].filter(Boolean).join('/');
  if (await browserFileExists(directory, target)) return {path: candidate.path, collisionPath: targetPath};
  const source = await candidate.ref.handle.getFile(),
    sourceBytes = new Uint8Array(await source.arrayBuffer()),
    destination = await directory.getFileHandle(target, {create: true}),
    writer = await destination.createWritable();
  await writer.write(sourceBytes);
  await writer.close();
  try {
    const written = await destination.getFile(),
      writtenBytes = new Uint8Array(await written.arrayBuffer());
    if (written.size !== source.size || (await sha256Bytes(writtenBytes)) !== (await sha256Bytes(sourceBytes)))
      throw new Error('The organized evidence copy could not be verified.');
  } catch (error) {
    await directory.removeEntry(target).catch(() => undefined);
    throw error;
  }
  try {
    await candidate.ref.parent.removeEntry(candidate.ref.name);
  } catch (error) {
    await directory.removeEntry(target).catch(() => undefined);
    throw error;
  }
  return {
    path: targetPath,
    ref: {kind: 'browser', path: targetPath, name: target, parent: directory, handle: destination}
  };
}
export async function normalizeEvidenceDate(
  root: StorageRoot,
  candidate: ScannedEvidence,
  requestedTarget: string
): Promise<EvidenceRenameResult> {
  await requireActiveLease(root);
  const target = preserveEvidenceExtension(candidate.filename, requestedTarget);
  if (target !== safeFilePart(target, 180)) throw new Error('The normalized evidence filename is invalid or too long.');
  const slash = candidate.path.lastIndexOf('/'),
    targetPath = `${slash >= 0 ? candidate.path.slice(0, slash + 1) : ''}${target}`;
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, portableNormalizeAction(candidate.path, target, fullRescanRunOpen), {
        method: 'POST'
      }),
      result = await decodeJsonResponse(
        response,
        'Evidence filename normalization',
        decodePathMutationResponse('renamed', 'Evidence filename normalization')
      );
    return {
      path: result.path,
      collisionPath: result.collision ? result.existing : undefined,
      queued: result.queued,
      cancelled: result.cancelled,
      unrecorded: result.unrecorded,
      hashes: result.sha256,
      ref: result.collision
        ? undefined
        : {
            kind: 'portable',
            systemId: root.systemId,
            path: result.path,
            name: result.path.split('/').pop() ?? target
          }
    };
  }
  if (isPortableFile(candidate.ref))
    throw new Error('The selected evidence file does not belong to this browser folder.');
  if (await browserFileExists(candidate.ref.parent, target)) return {path: candidate.path, collisionPath: targetPath};
  const source = await candidate.ref.handle.getFile(),
    sourceBytes = new Uint8Array(await source.arrayBuffer()),
    destination = await candidate.ref.parent.getFileHandle(target, {create: true}),
    writer = await destination.createWritable();
  await writer.write(sourceBytes);
  await writer.close();
  try {
    const written = await destination.getFile(),
      writtenBytes = new Uint8Array(await written.arrayBuffer());
    if (written.size !== source.size || (await sha256Bytes(writtenBytes)) !== (await sha256Bytes(sourceBytes)))
      throw new Error('The normalized evidence copy could not be verified.');
  } catch (error) {
    await candidate.ref.parent.removeEntry(target).catch(() => undefined);
    throw error;
  }
  try {
    await candidate.ref.parent.removeEntry(candidate.ref.name);
  } catch (error) {
    await candidate.ref.parent.removeEntry(target).catch(() => undefined);
    throw error;
  }
  return {
    path: targetPath,
    ref: {kind: 'browser', path: targetPath, name: target, parent: candidate.ref.parent, handle: destination}
  };
}
export function withStorageBatchTimeout<T>(
  label: string,
  operation: (signal: AbortSignal) => Promise<T>,
  signal?: AbortSignal
) {
  return withOperationTimeout(operation, {
    timeoutMs: evidenceMoveBatchTimeoutMs,
    message: `${label} did not finish within ten minutes. Processing continued with these files recorded in the error report for reconciliation.`,
    signal
  });
}
export type PortableMoveResult = {
  path: string;
  collision?: boolean | undefined;
  existing?: string | undefined;
  queued?: boolean | undefined;
  cancelled?: boolean | undefined;
  sha256?: string[] | undefined;
};
export const portableMoveResult = (
  root: PortableRoot,
  value: PortableMoveResult,
  fallbackName: string
): EvidenceRenameResult => ({
  path: value.path,
  collisionPath: value.collision ? value.existing : undefined,
  queued: value.queued,
  cancelled: value.cancelled,
  hashes: value.sha256,
  ref: value.collision
    ? undefined
    : {kind: 'portable', systemId: root.systemId, path: value.path, name: value.path.split('/').pop() ?? fallbackName}
});
export async function organizeEvidenceBatch(
  root: StorageRoot,
  moves: {candidate: ScannedEvidence; folder: string}[],
  signal?: AbortSignal
): Promise<EvidenceMoveOutcome<EvidenceRenameResult>[]> {
  if (!isPortableRoot(root)) return settleEach(moves, move => organizeEvidence(root, move.candidate, move.folder));
  await requireActiveLease(root);
  const response = await portableRequest(root, 'organize-batch', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify(
      moves.map(move => ({
        path: move.candidate.path,
        folder: move.folder,
        ...(fullRescanRunOpen ? {fullRescanRun: true} : {})
      }))
    ),
    signal
  });
  return evidenceMoveOutcomes(
    await response.json(),
    moves.length,
    (
      value: {
        organized: string;
        collision?: boolean;
        existing?: string;
        queued?: boolean;
        cancelled?: boolean;
        sha256?: string[];
      },
      index
    ) =>
      portableMoveResult(
        root,
        {
          path: value.organized,
          collision: value.collision,
          existing: value.existing,
          queued: value.queued === true,
          cancelled: value.cancelled === true,
          sha256: value.sha256
        },
        itemAt(moves, index).candidate.filename
      )
  );
}
export async function normalizeEvidenceDateBatch(
  root: StorageRoot,
  renames: {candidate: ScannedEvidence; target: string}[],
  signal?: AbortSignal
): Promise<EvidenceMoveOutcome<EvidenceRenameResult>[]> {
  if (!isPortableRoot(root))
    return settleEach(renames, rename => normalizeEvidenceDate(root, rename.candidate, rename.target));
  const prepared = renames.map(rename => {
      const target = preserveEvidenceExtension(rename.candidate.filename, rename.target);
      return target === safeFilePart(target, 180) ? {rename, target} : undefined;
    }),
    valid = prepared.filter(
      (item): item is {rename: {candidate: ScannedEvidence; target: string}; target: string} => item !== undefined
    );
  let sent: EvidenceMoveOutcome<EvidenceRenameResult>[] = [];
  if (valid.length) {
    await requireActiveLease(root);
    const response = await portableRequest(root, 'normalize-batch', {
      method: 'POST',
      headers: {'Content-Type': 'application/json'},
      body: JSON.stringify(
        valid.map(item => ({
          path: item.rename.candidate.path,
          filename: item.target,
          ...(fullRescanRunOpen ? {fullRescanRun: true} : {})
        }))
      ),
      signal
    });
    sent = evidenceMoveOutcomes(
      await response.json(),
      valid.length,
      (
        value: {renamed: string; collision?: boolean; existing?: string; queued?: boolean; cancelled?: boolean},
        index
      ) =>
        portableMoveResult(
          root,
          {
            path: value.renamed,
            collision: value.collision,
            existing: value.existing,
            queued: value.queued === true,
            cancelled: value.cancelled === true
          },
          itemAt(valid, index).target
        )
    );
  }
  let next = 0;
  return prepared.map((item): EvidenceMoveOutcome<EvidenceRenameResult> =>
    item
      ? itemAt(sent, next++)
      : {ok: false, error: new Error('The normalized evidence filename is invalid or too long.')}
  );
}
export async function resolveEvidenceCollision(
  root: StorageRoot,
  candidate: CollisionCandidate,
  keep: 'existing' | 'incoming'
) {
  const loser = keep === 'existing' ? candidate.incoming : candidate.existing,
    winner = keep === 'existing' ? candidate.existing : candidate.incoming,
    loserHash = keep === 'existing' ? candidate.incomingSha256 : candidate.existingSha256,
    archiveFilename =
      candidate.classification === 'Exact Duplicate' ? undefined : collisionArchiveFilename(loser.filename, loserHash),
    archiveCandidate: ArchiveCandidate = {
      id: `collision-archive:${candidate.id}`,
      userId: candidate.userId ?? '',
      kind: candidate.kind,
      filename: loser.filename,
      path: loser.path,
      currentFilename: winner.filename,
      reason: `${candidate.classification}; operator kept the ${keep === 'existing' ? 'already organized' : 'incoming'} file.`,
      archiveFilename,
      // Apply records the kept file, never the archive name of the other one, which therefore leaves the records.
      dropFromRecords: true,
      ref: loser.ref
    },
    {path: archived, queued: archivedAtCommit} = await archiveEvidenceResult(root, archiveCandidate, undefined, true);
  if (keep === 'existing')
    return {
      archived,
      archivedAtCommit,
      winnerPath: candidate.existing.path,
      winnerFilename: candidate.existing.filename
    };
  try {
    const targetFolder = candidate.targetFolder ?? artifactStorageFolder(candidate.kind),
      requireTargetFolder = () => {
        if (!targetFolder) throw new Error(`No canonical folder is configured for ${candidate.kind}.`);
        return targetFolder;
      };
    if (candidate.stage === 'Document-Type Organization') requireTargetFolder();
    const result =
      candidate.stage === 'Filename Normalization'
        ? await normalizeEvidenceDate(root, candidate.incoming, candidate.targetFilename)
        : candidate.stage === 'PDF Compression'
          ? {
              path: await compressLooseEvidence(root, {
                id: `collision-compress:${candidate.id}`,
                filename: candidate.incoming.filename,
                path: candidate.incoming.path,
                ref: candidate.incoming.ref
              })
            }
          : await organizeEvidence(root, candidate.incoming, requireTargetFolder());
    if (result.collisionPath) {
      if (archivedAtCommit && scanPathKey(result.collisionPath) === scanPathKey(candidate.existing.path))
        return {
          archived,
          archivedAtCommit,
          winnerPath: candidate.incoming.path,
          winnerFilename: candidate.incoming.filename,
          followUpError: keptAfterCommitMessage(candidate.stage)
        };
      throw new Error(`The authoritative incoming file still conflicts with ${result.collisionPath}.`);
    }
    applyEvidenceRename(candidate.incoming, result);
    return {
      archived,
      archivedAtCommit,
      winnerPath: result.path,
      winnerFilename: result.path.split('/').pop() ?? candidate.targetFilename
    };
  } catch (error) {
    return {
      archived,
      archivedAtCommit,
      winnerPath: candidate.incoming.path,
      winnerFilename: candidate.incoming.filename,
      followUpError: errorDetail(
        error,
        'The previous destination was archived, but the incoming file could not be moved into its canonical location. Run Sync again to finish organizing it.'
      )
    };
  }
}
export async function compressLooseEvidence(root: StorageRoot, candidate: ZipCandidate, signal?: AbortSignal) {
  throwIfSyncCancelled(signal);
  await requireActiveLease(root);
  if (isPortableRoot(root)) {
    const response = await portableRequest(root, `compress?path=${encodeURIComponent(candidate.path)}`, {
        method: 'POST',
        signal
      }),
      result = await decodeJsonResponse(
        response,
        'Evidence compression',
        decodePathMutationResponse('compressed', 'Evidence compression')
      );
    return result.path;
  }
  throw new Error(
    'Loose-PDF compression is available only in the protected local copy. Evidence in the system folder is never compressed or removed by the browser.'
  );
}
export type FlattenedSaarArchiveResult = {
  archived: {source: string; archived: string; queued: boolean}[];
  compressed: {source: string; compressed: string}[];
  errors: {item: ScannedEvidence; message: string}[];
  removedPaths: Set<string>;
};
export async function archiveFlattenedSaars(
  root: StorageRoot,
  evidence: ScannedEvidence[],
  signal: AbortSignal,
  onProgress?: (processed: number, total: number, filename: string) => void,
  /** Whether this Sync's content check already found the form fillable; undefined reads the file. */
  knownFillable?: (item: ScannedEvidence) => boolean | undefined,
  /**
   * Hears of each file as it is compressed or archived, also when the Sync is stopped before the result. waitingFrom: the
   * file's path, when its archive waits for Commit.
   */
  onChanged?: (audit: string, waitingFrom?: string) => void
): Promise<FlattenedSaarArchiveResult> {
  const candidates = evidence.filter(item => requiresSaarFormClassification(item.filename)),
    result: FlattenedSaarArchiveResult = {archived: [], compressed: [], errors: [], removedPaths: new Set<string>()};
  if (!candidates.length) return result;
  const classifications = await mapWithConcurrency(
    candidates,
    4,
    async item => {
      try {
        const fillable = knownFillable?.(item);
        if (fillable !== undefined) return {item, flattened: !fillable};
        const {bytes} = await readEvidencePayload(item.ref, signal, 20000, item.filename),
          inspected = inspectEvidenceBytes(item.filename, bytes),
          fields = await readSaarFormFields(inspected.pdfBytes);
        return {item, flattened: !fields.fillable};
      } catch (error) {
        throwIfSyncCancelled(signal);
        return {item, error: errorDetail(error, 'The SAAR form structure could not be classified.')};
      }
    },
    {
      signal,
      onCompleted: (completed, total, index) => onProgress?.(completed, total, itemAt(candidates, index).filename)
    }
  );
  for (const classification of classifications) {
    throwIfSyncCancelled(signal);
    if ('error' in classification) {
      result.errors.push({item: classification.item, message: classification.error});
      continue;
    }
    if (!classification.flattened) continue;
    const original = classification.item;
    let filename = original.filename,
      path = original.path,
      ref = original.ref;
    try {
      if (filename.toLowerCase().endsWith('.pdf')) {
        const compressed = await withStorageMutationTimeout(
            `Compressing flattened SAAR ${filename}`,
            operationSignal =>
              compressLooseEvidence(
                root,
                {id: `flattened-saar-compress:${path}`, filename, path, ref},
                operationSignal
              ),
            signal
          ),
          // split always returns at least one element, so the fallback is never used.
          compressedName = compressed.split('/').at(-1) ?? compressed;
        result.compressed.push({source: path, compressed});
        onChanged?.(`FLATTENED SAAR COMPRESSION: ${path} converted to verified ZIP ${compressed}`);
        path = compressed;
        filename = compressedName;
        if (isPortableFile(ref)) ref = {kind: 'portable', systemId: ref.systemId, path, name: compressedName};
        else
          ref = {
            kind: 'browser',
            path,
            name: compressedName,
            parent: ref.parent,
            handle: await ref.parent.getFileHandle(compressedName)
          };
      }
      // A recorded file on the system folder can have the name of this one in the local copy. The launcher then archives
      // only the file that the request gives the hash of. An approved newer SAAR takes the file's place in the records, and
      // nothing records the archive name: dropFromRecords.
      const sha256 = isPortableRoot(root) ? await hashEvidenceContainer(ref, filename, signal) : undefined,
        {path: archived, queued} = await withStorageMutationTimeout(
          `Permanently archiving flattened SAAR ${filename}`,
          operationSignal =>
            archiveEvidenceResult(
              root,
              {
                id: `flattened-saar:${path}`,
                userId: '',
                kind: 'SAAR',
                filename,
                path,
                currentFilename: '',
                sha256,
                dropFromRecords: true,
                ref
              },
              operationSignal
            ),
          signal
        );
      result.archived.push({source: original.path, archived, queued});
      onChanged?.(
        `FLATTENED SAAR ARCHIVE: ${original.path} moved to permanent organization SAAR Archive ${archived}${atCommitSuffix({queued})}`,
        queued ? original.path : undefined
      );
      result.removedPaths.add(scanPathKey(original.path));
    } catch (error) {
      throwIfSyncCancelled(signal);
      result.errors.push({
        item: original,
        message: errorDetail(error, 'The flattened SAAR could not be compressed and permanently archived.')
      });
    }
  }
  return result;
}
export async function storeComplianceReport(root: StorageRoot, filename: string, source: Uint8Array, direct = false) {
  const bytes = new Uint8Array(source.byteLength);
  bytes.set(source);
  // The launcher keeps the report in the local copy until Session Commit, checking only the Full Access lease it
  // holds in memory, so a portable save renews no lease over the network. direct is for a system held only briefly
  // (a Compliance Snapshot of another system): it has no Commit here, so the launcher checks the fence and writes its
  // System/Reports straight away.
  if (isPortableRoot(root)) {
    const action = direct ? 'report-direct' : 'report',
      response = await portableRequest(root, `${action}?filename=${encodeURIComponent(filename)}`, {
        method: 'POST',
        body: new Blob([bytes])
      });
    return decodeJsonResponse(response, 'Report storage', decodeComplianceReportReceipt);
  }
  await requireActiveLease(root);
  const directory = await browserSupportDirectory(root, 'Reports'),
    file = await directory.getFileHandle(filename, {create: true}),
    writer = await file.createWritable();
  await writer.write(bytes);
  await writer.close();
  const sha256 = await sha256Bytes(bytes);
  await writeTextFile(directory, `${filename}.sha256`, `${sha256}  ${filename}\n`);
  return {filename, saved: new Date().toISOString(), sha256};
}
/**
 * Lists the evidence for a check the operator started (Reconciliation, or archiving a deleted user's files). The
 * portable app reads its local workspace and the recorded locations without walking the shared folder. A
 * browser-mapped folder has no local database to read, so its folder is walked: these runs are started by the
 * operator and read file metadata only, unlike routine status, which still needs an explicit Full Rescan.
 */
export function locateEvidenceForCheck(
  root: StorageRoot,
  onProgress?: (processed: number, total?: number, filename?: string) => void
) {
  return refreshEvidenceLocations(root, onProgress, undefined, undefined, !isPortableRoot(root));
}
export async function refreshEvidenceLocations(
  root: StorageRoot,
  onProgress?: (processed: number, total?: number, filename?: string) => void,
  signal?: AbortSignal,
  organization?: string,
  fullRescan = false
) {
  throwIfSyncCancelled(signal);
  const evidence: ScannedEvidence[] = [],
    rejected: ScanRejection[] = [];
  if (isPortableRoot(root)) {
    const response = await portableRequest(
        root,
        `locations?full=${fullRescan ? '1' : '0'}${organization ? `&organization=${encodeURIComponent(organization)}` : ''}`,
        {signal}
      ),
      payload = await decodeJsonResponse(
        response,
        'Evidence locations',
        decodeEvidenceLocationsResponse,
        launcherSerializerByteLimit
      ),
      items = payload.items ?? [];
    onProgress?.(0, items.length);
    for (const [index, item] of items.entries()) {
      throwIfSyncCancelled(signal);
      const filename = oneLine(item.name),
        path = String(item.path)
          .replace(/[\r\n\u0000]/g, '')
          .trim(),
        ref: PortableFileRef = {kind: 'portable', systemId: root.systemId, path, name: filename};
      if (!path || path.length > 32767) rejected.push({filename, reason: 'The evidence path is invalid or too long.'});
      else if (item.error) rejected.push({filename, path, ref, reason: oneLine(item.error)});
      else evidence.push({id: path, path, filename, ref, size: item.size, lastModifiedUnixMs: item.lastModifiedUnixMs});
      onProgress?.(index + 1, items.length, filename);
    }
    return {
      evidence,
      rejected,
      scanned: items.length,
      skippedZips: payload.skippedZips ?? items.filter(item => /\.zip$/i.test(item.name)).length,
      skippedArchives: payload.skippedArchives ?? 0
    };
  }
  if (!fullRescan)
    throw new Error(
      'Folder discovery requires an explicit Full Rescan. For routine status, use the local copy in R.A.P.T.O.R. opened from its Windows launcher.'
    );
  const scope = organization ? await browserOrganizationScope(root, organization) : {directory: root, path: ''},
    pending: {directory: FileSystemDirectoryHandle; path: string; depth: number}[] = [
      {directory: scope.directory, path: scope.path, depth: 0}
    ];
  let scanned = 0,
    skippedArchives = 0;
  for (let current = pending.pop(); current; current = pending.pop()) {
    throwIfSyncCancelled(signal);
    if (current.depth > 25) throw new Error('Folder nesting limit exceeded while refreshing evidence locations.');
    const files: {path: string; filename: string; ref: BrowserFileRef}[] = [];
    for await (const [name, entry] of directoryEntries(current.directory)) {
      throwIfSyncCancelled(signal);
      const path = current.path ? `${current.path}/${name}` : name;
      if (entry.kind === 'directory') {
        const value = name.trim().toLowerCase(),
          rework = value === 'rework' || value.endsWith(' rework');
        if (managedEvidenceDirectory(name) && !rework) {
          if (value.endsWith(' archive')) skippedArchives++;
          continue;
        }
        pending.push({directory: entry, path, depth: current.depth + 1});
        continue;
      }
      if ((current.depth === 0 && browserRootControlFilename(name)) || !acceptsEvidenceExtension(name)) continue;
      if (scanned >= 100000) throw new Error('Evidence location limit exceeded.');
      scanned++;
      const filename = oneLine(name);
      files.push({
        path,
        filename,
        ref: {kind: 'browser', path, name: filename, parent: current.directory, handle: entry}
      });
    }
    // A mapped share answers each metadata read slowly, so a folder's files are read several at a time. Results are
    // added in the folder's own order, so the evidence list is the same as reading them one by one.
    const before = scanned - files.length,
      metadata = await mapWithConcurrency(
        files,
        8,
        async ({ref}): Promise<{size: number; lastModifiedUnixMs: number} | {error: string}> => {
          try {
            const file = await ref.handle.getFile();
            return {size: file.size, lastModifiedUnixMs: file.lastModified};
          } catch (error) {
            return {error: errorDetail(error, 'File metadata could not be read.')};
          }
        },
        {
          signal,
          onCompleted: (completed, _total, index) =>
            onProgress?.(before + completed, undefined, itemAt(files, index).filename)
        }
      );
    for (const [index, {path, filename, ref}] of files.entries()) {
      const read = itemAt(metadata, index);
      if ('error' in read) rejected.push({filename, path, ref, reason: read.error});
      else evidence.push({id: path, path, filename, ref, size: read.size, lastModifiedUnixMs: read.lastModifiedUnixMs});
    }
  }
  return {
    evidence,
    rejected,
    scanned,
    skippedZips: evidence.filter(item => /\.zip$/i.test(item.filename)).length,
    skippedArchives
  };
}
type EvidenceBatchAction = {
  action: 'archive' | 'rework' | 'compress' | 'unarchive';
  path: string;
  filename?: string;
  rework?: boolean;
  sha256?: string;
  fullRescanRun?: boolean;
  dropFromRecords?: boolean;
};
/** Sends several Clean Up, Unarchive, or archive actions in one launcher request; every file keeps its own result or error. */
async function evidenceActionBatch<Value>(
  root: PortableRoot,
  items: EvidenceBatchAction[],
  convert: (value: Record<string, unknown>) => Value,
  signal?: AbortSignal
) {
  throwIfSyncCancelled(signal);
  await requireActiveLease(root);
  const response = await portableRequest(root, 'evidence-batch', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify(items),
    signal
  });
  return evidenceMoveOutcomes(await response.json(), items.length, convert);
}
/** queued, when given, receives the path of each archive the launcher left for the next Commit. */
export async function archiveEvidenceBatch(
  root: StorageRoot,
  candidates: ArchiveCandidate[],
  signal?: AbortSignal,
  allowReworkSource = false,
  queued?: Set<string>,
  answers?: MoveAnswers
): Promise<EvidenceMoveOutcome<string>[]> {
  if (!isPortableRoot(root))
    return settleEach(candidates, candidate => archiveEvidence(root, candidate, signal, allowReworkSource));
  answers?.asked(candidates.length);
  return evidenceActionBatch(
    root,
    candidates.map(candidate => ({
      action: 'archive',
      path: candidate.path,
      filename: candidate.archiveFilename ?? '',
      rework: allowReworkSource,
      ...(candidate.sha256 ? {sha256: candidate.sha256} : {}),
      ...(fullRescanRunOpen ? {fullRescanRun: true} : {}),
      ...(candidate.dropFromRecords ? {dropFromRecords: true} : {})
    })),
    archiveBatchPath(queued, answers),
    signal
  );
}
/** queued gets the path of each candidate whose REWORK name on the system folder waits for the next Commit. */
export async function reworkEvidenceBatch(
  root: StorageRoot,
  candidates: ReworkCandidate[],
  signal?: AbortSignal,
  queued?: Set<string>
): Promise<EvidenceMoveOutcome<string>[]> {
  if (!isPortableRoot(root)) return settleEach(candidates, candidate => moveEvidenceToRework(root, candidate, signal));
  const waiting = new Set<string>(),
    outcomes = await evidenceActionBatch(
      root,
      candidates.map(candidate => ({
        action: 'rework',
        path: candidate.path,
        ...(fullRescanRunOpen ? {fullRescanRun: true} : {})
      })),
      reworkBatchPath(waiting),
      signal
    );
  queuedReworkPaths(candidates, outcomes, waiting).forEach(path => queued?.add(path));
  return outcomes;
}
export async function compressEvidenceBatch(
  root: StorageRoot,
  candidates: ZipCandidate[],
  signal?: AbortSignal
): Promise<EvidenceMoveOutcome<string>[]> {
  if (!isPortableRoot(root)) return settleEach(candidates, candidate => compressLooseEvidence(root, candidate, signal));
  return evidenceActionBatch(
    root,
    candidates.map(candidate => ({action: 'compress', path: candidate.path})),
    evidenceBatchPath('compressed', 'Evidence compression'),
    signal
  );
}
export type {UnarchiveBatchResult};
export async function unarchiveEvidenceBatch(
  root: StorageRoot,
  paths: string[],
  signal?: AbortSignal
): Promise<EvidenceMoveOutcome<UnarchiveBatchResult>[]> {
  if (!isPortableRoot(root))
    return paths.map(() => ({ok: false, error: new Error('Unarchive is available only from the Windows launcher.')}));
  return evidenceActionBatch(
    root,
    paths.map(path => ({action: 'unarchive', path})),
    decodeUnarchiveBatchResult,
    signal
  );
}
/** Archives several files for one user in batches, keeping one outcome per file in order. A file whose stored path cannot be resolved fails on its own. */
export async function archiveArtifactsBatch(
  root: StorageRoot,
  owner: UserRecord,
  artifacts: Artifact[],
  answers?: MoveAnswers
): Promise<EvidenceMoveOutcome<string>[]> {
  const located = await settleEach(artifacts, artifact => artifactEvidenceReference(root, owner, artifact)),
    ready = located.flatMap((item, index) => {
      if (!item.ok) return [];
      const artifact = itemAt(artifacts, index);
      return [
        {
          index,
          candidate: {
            id: `commit:${owner.id}:${item.value.path}`,
            userId: owner.id,
            kind: artifact.kind,
            filename: artifact.filename,
            path: item.value.path,
            currentFilename: artifact.filename,
            sha256: artifact.sha256,
            ref: item.value.ref
          }
        }
      ];
    });
  const outcomes: EvidenceMoveOutcome<string>[] = located.map(item =>
    item.ok ? {ok: false, error: new Error('The file was not archived.')} : {ok: false, error: item.error}
  );
  await runEvidenceMoveBatches(
    ready,
    batch =>
      withStorageBatchTimeout(`Archiving ${batch.length} file${batch.length === 1 ? '' : 's'}`, signal =>
        archiveEvidenceBatch(
          root,
          batch.map(item => item.candidate),
          signal,
          false,
          undefined,
          answers
        )
      ),
    (item, outcome) => {
      outcomes[item.index] = outcome;
    }
  );
  return outcomes;
}
