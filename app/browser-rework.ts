import {acceptsEvidenceExtension, evidenceFileLimit, inspectEvidenceBytes} from './evidence-validation';
import {sha256Bytes} from './backup-utils';
import {throwIfSyncCancelled} from './sync-utils';
import {organizationCleanupDirectory} from './document-renamer-utils';
import {oneLineText as oneLine} from './error-utils';
import {withReworkMarker} from './rework-marker';
import type {BrowserFileRef, ReworkCandidate} from './tracker-workflow-types';

/** Browser-mode (mapped folder through the File System Access API) Rework and cleanup file operations. */
const safeFilePart = (value: string, maxLength = 80) =>
  oneLine(value)
    .replace(/[<>:"/\\|?*]/g, '_')
    .replace(/[. ]+$/g, '')
    .slice(0, maxLength) || 'Unknown';
export async function browserFileExists(directory: FileSystemDirectoryHandle, name: string) {
  try {
    await directory.getFileHandle(name);
    return true;
  } catch (error) {
    if (error instanceof DOMException && error.name === 'NotFoundError') return false;
    throw error;
  }
}
export async function browserCleanupDirectory(
  root: FileSystemDirectoryHandle,
  path: string,
  category: 'Rework' | 'Archive'
) {
  const location = organizationCleanupDirectory(path, root.name, category);
  let organizationDirectory = root;
  for (const segment of location.relativeDirectory.split('/').filter(Boolean))
    organizationDirectory = await organizationDirectory.getDirectoryHandle(segment);
  return {
    directory: location.folder
      ? await organizationDirectory.getDirectoryHandle(location.folder, {create: true})
      : organizationDirectory,
    location
  };
}
/** Marks one correction file REWORK in its organization folder, extracting a one-PDF ZIP first. */
export async function moveEvidenceToReworkInBrowser(
  root: FileSystemDirectoryHandle,
  candidate: ReworkCandidate & {ref: BrowserFileRef},
  signal?: AbortSignal
) {
  if (!acceptsEvidenceExtension(candidate.filename))
    throw new Error('Only a PDF or a ZIP containing one PDF can be marked REWORK.');
  const rework = await browserCleanupDirectory(root, candidate.path, 'Rework'),
    directory = rework.directory,
    source = await candidate.ref.handle.getFile();
  if (source.size > evidenceFileLimit) throw new Error('The correction evidence exceeds the 100 MB file limit.');
  const sourceBytes = new Uint8Array(await source.arrayBuffer());
  throwIfSyncCancelled(signal);
  const zipSource = candidate.filename.toLowerCase().endsWith('.zip'),
    inspected = zipSource ? inspectEvidenceBytes(candidate.filename, sourceBytes) : undefined,
    requestedName = zipSource
      ? candidate.filename.toLowerCase().endsWith('.pdf.zip')
        ? candidate.filename.slice(0, -4)
        : (inspected!.pdfName.split('/').pop() ?? 'correction.pdf')
      : candidate.filename,
    safeName = withReworkMarker(
      safeFilePart(requestedName.toLowerCase().endsWith('.pdf') ? requestedName : `${requestedName}.pdf`, 180)
    ),
    dot = safeName.lastIndexOf('.'),
    stem = dot > 0 ? safeName.slice(0, dot) : safeName,
    extension = dot > 0 ? safeName.slice(dot) : '';
  let target = safeName;
  for (let index = 1; await browserFileExists(directory, target); index++) target = `${stem}_${index}${extension}`;
  const outputSource = inspected?.pdfBytes ?? sourceBytes,
    outputBytes = new Uint8Array(outputSource.byteLength);
  outputBytes.set(outputSource);
  const destination = await directory.getFileHandle(target, {create: true}),
    writer = await destination.createWritable();
  try {
    await writer.write(outputBytes);
    throwIfSyncCancelled(signal);
    await writer.close();
  } catch (error) {
    await writer.abort().catch(() => undefined);
    throw error;
  }
  try {
    const written = await destination.getFile(),
      writtenBytes = new Uint8Array(await written.arrayBuffer());
    throwIfSyncCancelled(signal);
    if (
      written.size !== outputBytes.byteLength ||
      (await sha256Bytes(writtenBytes)) !== (await sha256Bytes(outputBytes))
    )
      throw new Error('The REWORK PDF could not be verified.');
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
  return [rework.location.path, target].filter(Boolean).join('/');
}
export async function moveUnacceptedFileToRework(root: FileSystemDirectoryHandle, path: string, ref: BrowserFileRef) {
  const rework = await browserCleanupDirectory(root, path, 'Rework'),
    directory = rework.directory,
    safeName = withReworkMarker(safeFilePart(ref.name, 180)),
    dot = safeName.lastIndexOf('.'),
    stem = dot > 0 ? safeName.slice(0, dot) : safeName,
    extension = dot > 0 ? safeName.slice(dot) : '';
  let target = safeName;
  for (let index = 1; await browserFileExists(directory, target); index++) target = `${stem}_${index}${extension}`;
  const source = await ref.handle.getFile(),
    sourceBytes = new Uint8Array(await source.arrayBuffer()),
    destination = await directory.getFileHandle(target, {create: true}),
    writer = await destination.createWritable();
  await writer.write(sourceBytes);
  await writer.close();
  try {
    const written = await destination.getFile(),
      writtenBytes = new Uint8Array(await written.arrayBuffer());
    if (written.size !== source.size || (await sha256Bytes(writtenBytes)) !== (await sha256Bytes(sourceBytes)))
      throw new Error('The unaccepted-file REWORK copy could not be verified.');
  } catch (error) {
    await directory.removeEntry(target).catch(() => undefined);
    throw error;
  }
  try {
    await ref.parent.removeEntry(ref.name);
  } catch (error) {
    await directory.removeEntry(target).catch(() => undefined);
    throw error;
  }
  return [rework.location.path, target].filter(Boolean).join('/');
}
