'use client';

import {useState} from 'react';
import type {ProcessingStatus} from './ProcessingPanel';
import {runEvidenceMoveBatches, unarchiveAudit, unarchiveSummary} from '../application/evidence-move-batch';
import {errorAuditAction, errorDetail} from '../error-utils';
import {paginateItems} from '../pagination-utils';
import type {SystemRecord} from '../domain/tracker-models';
import type {StorageRoot, UnarchiveCandidate} from '../tracker-workflow-types';
import {
  appendAudits,
  isPortableRoot,
  portableRequest,
  reportOperationalError,
  requireActiveLease,
  writeErrorReport
} from '../storage-session';
import {warnAuditFailure} from '../system-storage';
import {unarchiveEvidenceBatch} from '../evidence-storage';
import {decodeUnarchiveSelectionResponse} from '../infrastructure/launcher-response-decoders';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders';
import {CleanupPagination} from './CleanupPagination';
import {StatusLine} from './StatusLine';

export function EvidenceUnarchiveModal({
  system,
  root,
  onProcessing
}: {
  system: SystemRecord;
  root: StorageRoot;
  onProcessing: (status: ProcessingStatus) => void;
}) {
  const [items, setItems] = useState<UnarchiveCandidate[]>([]),
    [page, setPage] = useState(0),
    [busy, setBusy] = useState(false),
    [message, setMessage] = useState('');
  const paged = paginateItems(items, Math.min(page, Math.max(0, Math.ceil(items.length / 20) - 1))),
    selected = items.filter(item => item.selected);
  async function choose(action: 'unarchive-select-folder' | 'unarchive-select-files') {
    if (!isPortableRoot(root)) {
      setMessage('Choose Folder and Choose ZIP Files work only in the R.A.P.T.O.R. Windows application.');
      return;
    }
    setBusy(true);
    setMessage('');
    try {
      await requireActiveLease(root);
      const response = await portableRequest(root, action, {method: 'POST'}),
        result = await decodeJsonResponse(response, 'Unarchive selection', decodeUnarchiveSelectionResponse);
      if (result.cancelled) {
        setMessage('Selection cancelled.');
        return;
      }
      const candidates = (result.items ?? []).map(item => ({...item, selected: true}));
      setItems(candidates);
      setPage(0);
      setMessage(
        candidates.length
          ? `${candidates.length} ZIP file${candidates.length === 1 ? '' : 's'} selected for review.`
          : 'No ZIP evidence was found in the selected location.'
      );
    } catch (error) {
      const reported = await reportOperationalError('Unarchive selection failed.', error, system.id, {
        fallback: 'The selected ZIP evidence could not be listed.'
      });
      setMessage(reported.message);
    } finally {
      setBusy(false);
    }
  }
  function selectPage(value: boolean) {
    const paths = new Set(paged.items.map(item => item.path));
    setItems(current => current.map(item => (paths.has(item.path) ? {...item, selected: value} : item)));
  }
  async function apply() {
    if (!isPortableRoot(root) || !selected.length) return;
    setBusy(true);
    setMessage('');
    const completed = new Set<string>(),
      queued = new Set<string>(),
      audits: string[] = [],
      failures: {item: UnarchiveCandidate; detail: string}[] = [];
    onProcessing({
      title: 'Unarchive Evidence',
      phase: 'Extracting Selected ZIP Evidence',
      processed: 0,
      total: selected.length,
      unit: 'files',
      state: 'running'
    });
    await runEvidenceMoveBatches(
      selected,
      batch =>
        unarchiveEvidenceBatch(
          root,
          batch.map(item => item.path)
        ),
      async (item, outcome, index) => {
        try {
          if (!outcome.ok) throw outcome.error;
          const result = outcome.value;
          completed.add(item.path);
          if (result.queued) queued.add(item.path);
          audits.push(unarchiveAudit(item.path, result));
        } catch (error) {
          const detail = errorDetail(error, 'The ZIP could not be safely extracted.');
          failures.push({item, detail});
          audits.push(errorAuditAction(`Unarchive failed for ${item.path}.`, detail));
          await writeErrorReport(`Unarchive failed for ${item.filename}.`, detail, system.id).catch(() => undefined);
        }
        onProcessing({
          title: 'Unarchive Evidence',
          phase: 'Extracting Selected ZIP Evidence',
          processed: index + 1,
          total: selected.length,
          unit: 'files',
          state: 'running',
          detail: item.filename
        });
      }
    );
    if (audits.length) warnAuditFailure(await appendAudits(audits, system.id));
    setItems(current =>
      current
        .filter(item => !completed.has(item.path))
        .map(item => {
          const failure = failures.find(value => value.item.path === item.path);
          return failure ? {...item, selected: false, error: failure.detail} : item;
        })
    );
    const detail = unarchiveSummary(completed.size, failures.length, queued.size);
    setMessage(detail);
    onProcessing({
      title: 'Unarchive Evidence',
      phase: failures.length ? 'Completed With Review Items' : 'Unarchive Complete',
      processed: selected.length,
      total: selected.length,
      unit: 'files',
      state: failures.length ? 'error' : 'complete',
      detail
    });
    setBusy(false);
  }
  return (
    <>
      <p className="eyebrow">User Administration</p>
      <h2>Unarchive Evidence</h2>
      <p className="hint">
        Choose a folder in <b>{system.name}</b> to find every ZIP in it and its subfolders, or choose ZIP files one by
        one. Each ZIP must hold exactly one readable PDF and, outside a Full Rescan, be in an Archive folder. The PDF is
        unzipped into this computer&apos;s protected local copy (beside the ZIP during a Full Rescan) and checked by
        SHA-256; the ZIP is kept. Commit copies the PDF beside its ZIP in the system folder while the ZIP is in an
        Archive folder, and lists it in the Recovery Center otherwise. Run Sync after making corrections.
      </p>
      {!isPortableRoot(root) && (
        <p className="renamer-message">
          Choose Folder and Choose ZIP Files work only in the R.A.P.T.O.R. Windows application.
        </p>
      )}
      <div className="message-actions">
        <button disabled={busy || !isPortableRoot(root)} onClick={() => void choose('unarchive-select-folder')}>
          Choose Folder
        </button>
        <button disabled={busy || !isPortableRoot(root)} onClick={() => void choose('unarchive-select-files')}>
          Choose ZIP Files
        </button>
      </div>
      {items.length > 0 && (
        <>
          <div className="message-actions">
            <button disabled={busy} onClick={() => selectPage(!paged.items.every(item => item.selected))}>
              {paged.items.every(item => item.selected) ? 'Clear Page' : 'Select All on Page'}
            </button>
            <button
              disabled={busy}
              onClick={() =>
                setItems(current => current.map(item => ({...item, selected: !current.every(value => value.selected)})))
              }
            >
              {items.every(item => item.selected) ? 'Clear All Files' : 'Select All Files'}
            </button>
          </div>
          <div className="sync-review-list">
            {paged.items.map(item => (
              <label key={item.path}>
                <input
                  type="checkbox"
                  disabled={busy}
                  checked={item.selected}
                  onChange={event =>
                    setItems(current =>
                      current.map(value =>
                        value.path === item.path ? {...value, selected: event.target.checked} : value
                      )
                    )
                  }
                />
                <span>
                  <strong>{item.filename}</strong>
                  <small>
                    {item.folder || 'System Folder'} · {Math.max(1, Math.ceil(item.size / 1024)).toLocaleString()} KB
                    {item.extracted ? ' · PDF already waiting in the local copy for Commit' : ''}
                    {item.error ? (
                      <>
                        <br />
                        {item.error}
                      </>
                    ) : null}
                  </small>
                </span>
              </label>
            ))}
          </div>
          <CleanupPagination {...paged} onPage={setPage} />
        </>
      )}
      <StatusLine message={message} />
      {items.length > 0 && (
        <div className="dialog-actions">
          <button className="primary full" disabled={busy || !selected.length} onClick={() => void apply()}>
            {busy ? 'Working…' : `Unarchive ${selected.length} Selected File${selected.length === 1 ? '' : 's'}`}
          </button>
        </div>
      )}
    </>
  );
}
