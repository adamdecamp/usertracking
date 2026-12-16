'use client';

import {useEffect, useRef, useState} from 'react';
import {
  analyzeSaarForm,
  readSaarFormStatus,
  saarFormLimit,
  saveSaarForm,
  type SaarFormAnalysis,
  type SaarFormRequest
} from '../application/saar-form-setup';
import {
  saarFieldMapProblems,
  saarStageKeys,
  saarStageLabels,
  saarStageOptional,
  saarStageOrder,
  type SaarFieldMap
} from '../domain/saar-stages';
import type {SaarFormStatus} from '../infrastructure/saar-form-contract';

const failure = (caught: unknown, fallback: string) => (caught instanceof Error ? caught.message : fallback);

/**
 * System Tools > DD 2875 Form. The operator chooses the official blank DD 2875 and confirms which signature field
 * belongs to each stage; RAPTOR keeps both in the system's Template folder. Read-Only Access sees the status only.
 */
export function SaarFormSetup({
  systemId,
  request,
  canWrite
}: {
  systemId: string;
  request?: SaarFormRequest | undefined;
  canWrite: boolean;
}) {
  const [status, setStatus] = useState<SaarFormStatus>(),
    [chosen, setChosen] = useState<{name: string; bytes: Uint8Array; analysis: SaarFormAnalysis}>(),
    [map, setMap] = useState<SaarFieldMap>({}),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [message, setMessage] = useState('');
  const input = useRef<HTMLInputElement>(null),
    latest = useRef(request);
  useEffect(() => {
    latest.current = request;
  });
  useEffect(() => {
    let active = true;
    const current = latest.current;
    if (!current) {
      setError("Map this system's folder in RAPTOR to set up its DD 2875 form.");
      return;
    }
    readSaarFormStatus(current).then(
      value => {
        if (active) setStatus(value);
      },
      caught => {
        if (active) setError(failure(caught, 'The DD 2875 form status could not be read.'));
      }
    );
    return () => {
      active = false;
    };
  }, [systemId]);
  const choose = async (file: File | undefined) => {
    setError('');
    setMessage('');
    setChosen(undefined);
    if (!file) return;
    if (file.size > saarFormLimit) {
      setError('Choose a DD 2875 PDF of up to 25 MB.');
      return;
    }
    setBusy(true);
    try {
      const bytes = new Uint8Array(await file.arrayBuffer()),
        analysis = await analyzeSaarForm(bytes);
      setChosen({name: file.name, bytes, analysis});
      setMap(analysis.suggested);
    } catch (caught) {
      setError(failure(caught, 'The PDF could not be read.'));
    } finally {
      setBusy(false);
      if (input.current) input.current.value = '';
    }
  };
  const save = async () => {
    if (!chosen || !request) return;
    setBusy(true);
    setError('');
    try {
      const next = await saveSaarForm(request, chosen.bytes, map);
      setStatus(next);
      setChosen(undefined);
      setMessage(`${chosen.name} is now this system's DD 2875 form.`);
    } catch (caught) {
      setError(failure(caught, 'The DD 2875 form could not be saved.'));
    } finally {
      setBusy(false);
    }
  };
  const fieldNames = chosen?.analysis.fields.map(field => field.name) ?? [],
    problems = chosen ? saarFieldMapProblems(map, fieldNames) : [];
  return (
    <section className="saar-form-setup" aria-label="DD 2875 Form">
      <p className="eyebrow">System Tools</p>
      <h2>DD 2875 Form</h2>
      <p className="hint">
        RAPTOR attaches this blank DD 2875 to the first draft of a SAAR request, checks that returned copies are this
        form, and tracks each signature stage from the signature field chosen for it. Use the current official form.
        Signers still sign in their own PDF reader; RAPTOR never signs.
      </p>
      {status?.configured && (
        <div className="audit-summary">
          <span>
            <b>Set Up</b>Template\{status.filename}
          </span>
          <span>
            <b>{new Date(status.saved).toLocaleString()}</b>Saved
          </span>
          <span>
            <b>{status.sha256.slice(0, 12)}…</b>SHA-256
          </span>
        </div>
      )}
      {status?.configured && (
        <ul className="saar-stage-map">
          {saarStageKeys.map(stage => (
            <li key={stage}>
              <b>{saarStageLabels[stage]}</b> <span>{status.map[stage] ?? 'Not on this form'}</span>
            </li>
          ))}
        </ul>
      )}
      {status && !status.configured && (
        <p className={status.problem ? 'restore-warning' : 'hint'} role={status.problem ? 'alert' : undefined}>
          {status.problem ?? 'No DD 2875 form is set up for this system yet.'}
        </p>
      )}
      {message && (
        <p className="hint" role="status">
          {message}
        </p>
      )}
      {error && (
        <p className="restore-warning" role="alert">
          {error}
        </p>
      )}
      {canWrite && request && (
        <>
          <div className="directory-actions">
            <input
              ref={input}
              type="file"
              accept="application/pdf,.pdf"
              aria-label="Choose Blank DD 2875"
              disabled={busy}
              onChange={event => void choose(event.target.files?.[0])}
              hidden
            />
            <button type="button" disabled={busy} onClick={() => input.current?.click()}>
              {busy && !chosen ? 'Reading…' : status?.configured ? 'Replace Blank DD 2875…' : 'Choose Blank DD 2875…'}
            </button>
          </div>
          {chosen && (
            <>
              <h3>Signature Fields in {chosen.name}</h3>
              <p className="hint">
                Choose the signature field each stage signs. Suggestions come from your form&apos;s field names; check
                each one against the form. Signing order follows the form, with Part IV last.
              </p>
              <div className="form-grid">
                {saarStageKeys.map(stage => (
                  <label key={stage}>
                    <span>{saarStageLabels[stage]}</span>
                    <select
                      aria-label={saarStageLabels[stage]}
                      value={map[stage] ?? ''}
                      onChange={event => setMap(current => ({...current, [stage]: event.target.value || undefined}))}
                    >
                      <option value="">{saarStageOptional(stage) ? 'Not on this form' : 'Choose…'}</option>
                      {chosen.analysis.fields.map(field => (
                        <option key={field.name} value={field.name}>
                          {field.name}
                          {field.page ? ` (page ${field.page})` : ''}
                        </option>
                      ))}
                    </select>
                  </label>
                ))}
              </div>
              {problems.length === 0 && (
                <p className="hint">
                  Signing order on this form:{' '}
                  {saarStageOrder(map, fieldNames)
                    .map(stage => saarStageLabels[stage])
                    .join(' → ')}
                  .
                </p>
              )}
              {problems.length > 0 && (
                <ul className="hint">
                  {problems.map(problem => (
                    <li key={problem}>{problem}</li>
                  ))}
                </ul>
              )}
              <div className="form-actions">
                <button type="button" disabled={busy} onClick={() => setChosen(undefined)}>
                  Cancel
                </button>
                <button
                  type="button"
                  className="primary"
                  disabled={busy || problems.length > 0}
                  onClick={() => void save()}
                >
                  {busy ? 'Saving…' : 'Save DD 2875 Form'}
                </button>
              </div>
            </>
          )}
        </>
      )}
    </section>
  );
}
