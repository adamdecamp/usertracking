import {
  decodeNewSaarHandleResponse,
  decodeNewSaarListResponse,
  decodeNewSaarMoveResponse,
  decodeNewSaarOpenResponse,
  decodeNewSaarRestoreResponse,
  type NewSaarAction,
  type NewSaarClearReason,
  type NewSaarHandleResponse,
  type NewSaarListResponse,
  type NewSaarMoveResponse,
  type NewSaarRestoreResponse
} from './portable-contracts.ts';
import {decodeJsonResponse, type RuntimeDecoder} from './runtime-decoders.ts';

/**
 * Thin clients for the launcher's New SAARs routes. Each takes the storage request function the caller already uses
 * (the same shape as the SAAR request routes), shapes the request and checks the reply; the screens decide what to do.
 * All of them are refused in Read-Only and touch only this computer's local workspace.
 */
export type NewSaarsRequest = (action: string, init?: RequestInit) => Promise<Response>;

const replyLimit = 1024 * 1024;
const jsonPost = (body: unknown): RequestInit => ({
  method: 'POST',
  headers: {'Content-Type': 'application/json'},
  body: JSON.stringify(body)
});

async function failure(response: Response, fallback: string) {
  return new Error((await response.text().catch(() => '')).slice(0, 300) || fallback);
}

async function reply<T>(response: Response, context: string, decoder: RuntimeDecoder<T>): Promise<T> {
  if (!response.ok) throw await failure(response, `${context} did not complete.`);
  return decodeJsonResponse(response, context, decoder, replyLimit);
}

async function sha256Hex(bytes: Uint8Array) {
  const copy = new Uint8Array(bytes.byteLength);
  copy.set(bytes);
  const digest = await globalThis.crypto.subtle.digest('SHA-256', copy.buffer);
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
}

/** The waiting files of one organization, or of every organization, and the handled files that can be put back. */
export async function listNewSaars(send: NewSaarsRequest, organization?: string): Promise<NewSaarListResponse> {
  const query = organization === undefined ? '' : `?organization=${encodeURIComponent(organization)}`;
  return reply(await send(`new-saar-list${query}`), 'New SAARs listing', decodeNewSaarListResponse);
}

/** One waiting file's bytes, checked against the SHA-256 it was listed with. */
export async function readNewSaarFile(
  send: NewSaarsRequest,
  organization: string,
  file: string,
  sha256: string
): Promise<Uint8Array> {
  const response = await send(
    `new-saar-file?organization=${encodeURIComponent(organization)}&file=${encodeURIComponent(file)}&sha256=${encodeURIComponent(sha256)}`
  );
  if (!response.ok) throw await failure(response, 'The file in the New SAARs folder could not be read.');
  const bytes = new Uint8Array(await response.arrayBuffer());
  if ((await sha256Hex(bytes)) !== sha256.toLowerCase())
    throw new Error('The file in the New SAARs folder changed after it was listed. Check again.');
  return bytes;
}

/** Creates the organization's New SAARs folder if needed and opens it in Explorer. */
export async function openNewSaarsFolder(send: NewSaarsRequest, organization: string): Promise<void> {
  await reply(
    await send('new-saar-open', jsonPost({organization})),
    'Open New SAARs folder',
    decodeNewSaarOpenResponse
  );
}

export type NewSaarHandleInput = {organization: string; file: string; sha256: string} & (
  | {action: Extract<NewSaarAction, 'add-to-request' | 'start-request'>; requestId: string}
  | {action: Extract<NewSaarAction, 'file-on-user' | 'add-user' | 'disable-user'>; userId: string; evidence?: string}
  | {action: 'clear'; reason: NewSaarClearReason}
);

/** Moves a waiting file into the local handled area once its action succeeded (or it is cleared). */
export async function handleNewSaar(send: NewSaarsRequest, input: NewSaarHandleInput): Promise<NewSaarHandleResponse> {
  const handled = await reply(
    await send('new-saar-handle', jsonPost(input)),
    'New SAARs handled move',
    decodeNewSaarHandleResponse
  );
  if (handled.sha256 !== input.sha256.toLowerCase())
    throw new Error('The launcher did not confirm the file that was moved.');
  return handled;
}

/** Put back: moves a handled file to its New SAARs folder again while its action is not in the record. */
export async function restoreNewSaar(
  send: NewSaarsRequest,
  input: {organization: string; id: string; sha256: string}
): Promise<NewSaarRestoreResponse> {
  const restored = await reply(
    await send('new-saar-restore', jsonPost(input)),
    'New SAARs put back',
    decodeNewSaarRestoreResponse
  );
  if (restored.sha256 !== input.sha256.toLowerCase())
    throw new Error('The launcher did not confirm the file that was put back.');
  return restored;
}

/**
 * Sync review's Move to New SAARs folder: moves one file that belongs to an open SAAR request from directly in its
 * organization folder (`Organizations/<ORG>/<file>`) into that organization's New SAARs folder on this computer. When
 * Sync knew the file's SHA-256, a file that changed since is refused.
 */
export async function moveSyncFileToNewSaars(
  send: NewSaarsRequest,
  input: {path: string; sha256?: string | undefined}
): Promise<NewSaarMoveResponse> {
  const moved = await reply(
    await send('new-saar-move', jsonPost(input.sha256 ? input : {path: input.path})),
    'Move to New SAARs folder',
    decodeNewSaarMoveResponse
  );
  if (input.sha256 && moved.sha256 !== input.sha256.toLowerCase())
    throw new Error('The launcher did not confirm the file that was moved.');
  return moved;
}
