'use client';

import {restoredAnyway} from '../application/guided-restore.ts';
import {useState} from 'react';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';
import {
  booleanValue,
  numberValue,
  objectValue,
  optionalBoolean,
  optionalString,
  stringValue,
  type RuntimeDecoder
} from '../infrastructure/runtime-decoders.ts';
import {
  decodeMoveDismiss,
  decodeMoveRetry,
  decodeMoveReviewList,
  moveReviewDismissAudit,
  moveReviewRetryAudit,
  type MoveReviewItem
} from '../application/move-review.ts';
import {requestConfirmation} from './ConfirmationCenter';

export type RecoveryRetry = {
  key: string;
  operationId?: string | undefined;
  action: string;
  organization?: string | undefined;
  message: string;
  attempts: number;
  state: 'pending' | 'deferred' | 'damaged';
  lastFailedAtUtc?: string | undefined;
};
export type RecoveryStatus = {
  recoveryRun: null | {
    runId?: string | undefined;
    action?: string | undefined;
    organization?: string | undefined;
    state?: string | undefined;
    stage?: string | undefined;
    updatedAtUtc?: string | undefined;
    message?: string | undefined;
    recoverable?: boolean | undefined;
  };
  retryQueue: RecoveryRetry[];
  pendingRetries: number;
  automaticDeletion: false;
};
export type CatalogRecoveryStatus = {
  available: boolean;
  current: null | {file: string; sha256: string; savedAtUtc: string};
  previous: null | {file: string; sha256: string; savedAtUtc: string};
  automaticRollback?: false | undefined;
  updatedAtUtc?: string | undefined;
};

type Request = (action: string, init?: RequestInit) => Promise<Response>;
type Options = {
  request?: Request | undefined;
  system?: {id: string; name: string} | undefined;
  canWrite: boolean;
  operator: string;
  applicationVersion: string;
  ruleSetVersion: string;
  onManifestRestored: (value: unknown) => Promise<unknown>;
  /**
   * After Try Again re-arms a file move, or Keep Where It Is leaves the file in place: point the records that name any
   * path in `from` at `to` and save them locally: only the records of the Document, the ones with no hash or one of
   * `hashes`.
   */
  onMoveRetargeted?: ((from: readonly string[], to: string, hashes: string[]) => Promise<void>) | undefined;
  onAudit: (action: string) => Promise<void>;
  /** True, with a notice, while the last Commit still writes its copies: the launcher then refuses what is read here. */
  waits?: (() => boolean) | undefined;
  onError: (context: string, error: unknown, fallback: string) => Promise<string>;
};
const sha256 = (value: string) => /^[a-f0-9]{64}$/i.test(value);
const optionalRun = (value: unknown) => {
  if (value === null) return null;
  const context = 'Recovery Center',
    record = objectValue(value, context, '$.recoveryRun');
  return {
    runId: optionalString(record, 'runId', context, 100),
    action: optionalString(record, 'action', context, 100),
    organization: optionalString(record, 'organization', context, 200),
    state: optionalString(record, 'state', context, 30),
    stage: optionalString(record, 'stage', context, 100),
    updatedAtUtc: optionalString(record, 'updatedAtUtc', context, 50),
    message: optionalString(record, 'message', context, 2000),
    recoverable: optionalBoolean(record, 'recoverable', context)
  };
};
const decodeRecoveryStatus: RuntimeDecoder<RecoveryStatus> = value => {
  const context = 'Recovery Center',
    record = objectValue(value, context),
    input = record.retryQueue;
  if (!Array.isArray(input) || input.length > 1000) throw new Error(`${context} returned an invalid retry queue.`);
  const retryQueue = input.map((value, index) => {
      const item = objectValue(value, context, `$.retryQueue[${index}]`),
        state = stringValue(item.state, context, `$.retryQueue[${index}].state`, 30);
      if (!['pending', 'deferred', 'damaged'].includes(state))
        throw new Error(`${context} returned an invalid retry state.`);
      return {
        key: stringValue(item.key, context, `$.retryQueue[${index}].key`, 200),
        operationId: optionalString(item, 'operationId', context, 100),
        action: stringValue(item.action, context, `$.retryQueue[${index}].action`, 100),
        organization: optionalString(item, 'organization', context, 200),
        message: stringValue(item.message, context, `$.retryQueue[${index}].message`, 2000),
        attempts: numberValue(item.attempts, context, `$.retryQueue[${index}].attempts`, 0, 100000),
        state: state as RecoveryRetry['state'],
        lastFailedAtUtc: optionalString(item, 'lastFailedAtUtc', context, 50)
      };
    }),
    pendingRetries = numberValue(record.pendingRetries, context, '$.pendingRetries', 0, 1000),
    automaticDeletion = booleanValue(record.automaticDeletion, context, '$.automaticDeletion');
  if (automaticDeletion || pendingRetries !== retryQueue.filter(item => item.state === 'pending').length)
    throw new Error(`${context} returned contradictory recovery policy data.`);
  return {recoveryRun: optionalRun(record.recoveryRun), retryQueue, pendingRetries, automaticDeletion: false};
};
const decodeCatalogHead = (value: unknown, path: string) => {
  if (value === null) return null;
  const context = 'Catalog recovery',
    record = objectValue(value, context, path),
    hash = stringValue(record.sha256, context, `${path}.sha256`, 64);
  if (!sha256(hash)) throw new Error(`${context} returned an invalid catalog hash.`);
  return {
    file: stringValue(record.file, context, `${path}.file`, 500),
    sha256: hash,
    savedAtUtc: stringValue(record.savedAtUtc, context, `${path}.savedAtUtc`, 50)
  };
};
const decodeCatalogRecovery: RuntimeDecoder<CatalogRecoveryStatus> = value => {
  const context = 'Catalog recovery',
    record = objectValue(value, context),
    automaticRollback = optionalBoolean(record, 'automaticRollback', context);
  if (automaticRollback) throw new Error(`${context} returned an unsafe automatic rollback policy.`);
  return {
    available: booleanValue(record.available, context, '$.available'),
    current: decodeCatalogHead(record.current, '$.current'),
    previous: decodeCatalogHead(record.previous, '$.previous'),
    automaticRollback: false,
    updatedAtUtc: optionalString(record, 'updatedAtUtc', context, 50)
  };
};

export function useRecoveryCenter(options: Options) {
  const [open, setOpen] = useState(false),
    [status, setStatus] = useState<RecoveryStatus | null>(null),
    [catalog, setCatalog] = useState<CatalogRecoveryStatus | null>(null),
    [loading, setLoading] = useState(false),
    [error, setError] = useState(''),
    [moveReviews, setMoveReviews] = useState<MoveReviewItem[]>([]);
  async function refresh() {
    if (!options.request || options.waits?.()) return;
    setStatus(null);
    setCatalog(null);
    setError('');
    setLoading(true);
    setOpen(true);
    try {
      const [runResponse, catalogResponse] = await Promise.all([
        options.request('recovery'),
        options.request('catalog-recovery')
      ]);
      setStatus(await decodeJsonResponse(runResponse, 'Recovery Center', decodeRecoveryStatus, 2 * 1024 * 1024));
      setCatalog(await decodeJsonResponse(catalogResponse, 'Catalog recovery', decodeCatalogRecovery, 512 * 1024));
      // File moves left for review are Full Access state in the local copy; Read-Only has none to show.
      setMoveReviews(
        options.canWrite
          ? await decodeJsonResponse(
              await options.request('share-move-review'),
              'File move review',
              decodeMoveReviewList,
              4 * 1024 * 1024
            )
          : []
      );
    } catch (cause) {
      setError(await options.onError('Recovery Center status failed.', cause, 'Recovery status could not be loaded.'));
    } finally {
      setLoading(false);
    }
  }
  async function defer(key: string) {
    if (!options.request || !options.canWrite) return;
    try {
      await options.request(`recovery-defer?key=${encodeURIComponent(key)}`, {method: 'POST'});
      await refresh();
    } catch (cause) {
      setError(
        await options.onError('Recovery item deferral failed.', cause, 'The recovery item could not be deferred.')
      );
    }
  }
  async function reviewMove(item: MoveReviewItem, operation: 'retry' | 'dismiss') {
    if (!options.request || !options.canWrite) return;
    try {
      const response = await options.request('share-move-review', {
        method: 'POST',
        // path picks one of several old copies of the same Document (all listed under its key).
        body: JSON.stringify({operation, key: item.key, path: item.path})
      });
      if (operation === 'retry') {
        const moved = await decodeJsonResponse(response, 'File move retry', decodeMoveRetry, 64 * 1024);
        await options.onMoveRetargeted?.(moved.from, moved.to, moved.hashes);
        await options.onAudit(moveReviewRetryAudit(item, moved.to));
      } else {
        const kept = await decodeJsonResponse(response, 'File move dismissal', decodeMoveDismiss, 64 * 1024);
        if (kept) await options.onMoveRetargeted?.(kept.from, kept.to, kept.hashes);
        await options.onAudit(moveReviewDismissAudit(item));
      }
      await refresh();
    } catch (cause) {
      setError(await options.onError('File move review failed.', cause, 'The file move review could not be updated.'));
    }
  }
  async function restorePrevious() {
    if (
      !options.request ||
      !options.canWrite ||
      !(await requestConfirmation({
        title: 'Restore the Earlier Records?',
        summary:
          'The records saved before the latest Commit or restore will replace the current records. Evidence files will not be moved or deleted.',
        items: [
          `Current records: ${catalog?.current?.file ?? 'Unavailable'}`,
          `Earlier records: ${catalog?.previous?.file ?? 'Unavailable'}`,
          'Uncommitted changes to records on this computer: replaced too; a copy is kept in Recovery Archives on this computer',
          'Evidence files: unchanged',
          'Action: recorded in the audit log'
        ],
        confirmLabel: 'Restore Earlier Records',
        danger: true
      }))
    )
      return;
    setLoading(true);
    try {
      await options.request(`catalog-restore-previous?expected=${catalog?.previous?.sha256 ?? ''}`, {method: 'POST'});
      const response = await options.request('manifest');
      await options.onManifestRestored(await response.json());
      await options.onAudit(
        'RECOVERY CENTER: operator restored the previous verified database catalog; evidence files were unchanged'
      );
      await refresh();
    } catch (cause) {
      setError(
        await (restoredAnyway(cause)
          ? options.onError('The earlier records were restored, but a step after it failed.', cause, '')
          : options.onError('Previous catalog restoration failed.', cause, 'The earlier records were not restored.'))
      );
    } finally {
      setLoading(false);
    }
  }
  function download() {
    if (!status || !options.system) return;
    const generatedAtUtc = new Date().toISOString(),
      payload = JSON.stringify(
        {
          application: 'R.A.P.T.O.R.',
          applicationVersion: options.applicationVersion,
          ruleSetVersion: options.ruleSetVersion,
          generatedAtUtc,
          informationSystem: options.system,
          operator: options.operator,
          recovery: status,
          catalog
        },
        null,
        2
      ),
      link = document.createElement('a'),
      url = URL.createObjectURL(new Blob([payload], {type: 'application/json;charset=utf-8'}));
    link.href = url;
    link.download = `${options.system.name.replace(/[^a-z0-9._-]+/gi, '_').slice(0, 100)}_Recovery_${generatedAtUtc.slice(0, 10).replaceAll('-', '')}.json`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 0);
  }
  return {
    open,
    status,
    catalog,
    loading,
    error,
    show: refresh,
    close: () => setOpen(false),
    defer,
    moveReviews,
    retryMove: (item: MoveReviewItem) => reviewMove(item, 'retry'),
    dismissMove: (item: MoveReviewItem) => reviewMove(item, 'dismiss'),
    restorePrevious,
    download
  };
}
export type RecoveryCenterController = ReturnType<typeof useRecoveryCenter>;
