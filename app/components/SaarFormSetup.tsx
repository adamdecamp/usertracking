'use client';

import {useEffect, useRef, useState} from 'react';
import {
  analyzeSaarForm,
  readSaarTemplateStatus,
  saarFieldChoiceLabel,
  saarFormLimit,
  saveSaarForm,
  setSaarDefaultTemplate,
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
import {saarTemplateLabel, saarTemplateProblemText, type StoredSaarTemplate} from '../domain/saar-templates';
import type {SaarTemplatesStatus} from '../infrastructure/saar-form-contract';

const failure = (caught: unknown, fallback: string) => (caught instanceof Error ? caught.message : fallback);
/** Template rows in the launcher's order: the first template, then rev2, rev3 and on. */
const templateOrder = (id: string) => (id === 'blank' ? 0 : Number(id.slice(3)));

/** What the chosen PDF is for: a new template, or replacing one that is stored. */
type Target = {kind: 'add'} | {kind: 'replace'; id: string; name: string; label: string; isDefault: boolean};

/**
 * System Tools > DD 2875 Form. A system keeps one or more blank DD 2875 templates, for example the current revision and
 * the one being phased out, each with the signature field chosen for every stage; RAPTOR keeps them in the system's
 * Template folder. New requests attach the default template; returned copies on any stored template are recognized.
 * Read-Only Access sees the list only.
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
  const [status, setStatus] = useState<SaarTemplatesStatus>(),
    [chosen, setChosen] = useState<{name: string; bytes: Uint8Array; analysis: SaarFormAnalysis; target: Target}>(),
    [map, setMap] = useState<SaarFieldMap>({}),
    [label, setLabel] = useState(''),
    [makeDefault, setMakeDefault] = useState(false),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [message, setMessage] = useState('');
  const input = useRef<HTMLInputElement>(null),
    pending = useRef<Target>({kind: 'add'}),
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
    readSaarTemplateStatus(current).then(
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
  const pick = (target: Target) => {
    pending.current = target;
    input.current?.click();
  };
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
        analysis = await analyzeSaarForm(bytes),
        target = pending.current;
      setChosen({name: file.name, bytes, analysis, target});
      setMap(analysis.suggested);
      setLabel(target.kind === 'replace' ? target.label : '');
      setMakeDefault(false);
    } catch (caught) {
      setError(failure(caught, 'The PDF could not be read.'));
    } finally {
      setBusy(false);
      if (input.current) input.current.value = '';
    }
  };
  const templates = status?.templates ?? [],
    problems = status?.problems ?? [];
  const save = async () => {
    if (!chosen || !request) return;
    setBusy(true);
    setError('');
    try {
      const {target} = chosen,
        next = await saveSaarForm(request, chosen.bytes, map, {
          label,
          ...(target.kind === 'replace' ? {id: target.id} : {}),
          makeDefault
        });
      setStatus(next);
      setChosen(undefined);
      setMessage(
        target.kind === 'replace'
          ? `${target.name} now uses ${chosen.name}.${makeDefault ? ' New requests attach it.' : ''}`
          : templates.length
            ? `${chosen.name} is added as a DD 2875 template.${makeDefault ? ' New requests attach it.' : ''}`
            : `${chosen.name} is now this system's DD 2875 form.`
      );
    } catch (caught) {
      setError(failure(caught, 'The DD 2875 form could not be saved.'));
    } finally {
      setBusy(false);
    }
  };
  const chooseDefault = async (template: StoredSaarTemplate) => {
    if (!request) return;
    setBusy(true);
    setError('');
    setMessage('');
    try {
      setStatus(await setSaarDefaultTemplate(request, template.id));
      setMessage(`New requests now attach ${saarTemplateLabel(template)}.`);
    } catch (caught) {
      setError(failure(caught, 'The default DD 2875 template could not be changed.'));
    } finally {
      setBusy(false);
    }
  };
  const fieldNames = chosen?.analysis.fields.map(field => field.name) ?? [],
    mapProblems = chosen ? saarFieldMapProblems(map, fieldNames) : [];
  const rows = [
    ...templates.map(template => ({id: template.id, template})),
    ...problems
      .filter(problem => !templates.some(template => template.id === problem.id))
      .filter((problem, index, all) => all.findIndex(item => item.id === problem.id) === index)
      .map(problem => ({id: problem.id, template: undefined}))
  ].sort((left, right) => templateOrder(left.id) - templateOrder(right.id));
  const offerDefault =
    !!chosen && templates.length > 0 && !(chosen.target.kind === 'replace' && chosen.target.isDefault);
  return (
    <section className="saar-form-setup" aria-label="DD 2875 Form">
      <p className="eyebrow">System Tools</p>
      <h2>DD 2875 Form</h2>
      <p className="hint">
        RAPTOR attaches the default template to the first draft of every new SAAR request. Returned, received and filed
        SAARs are recognized on any template stored here, and each one&apos;s signature stages are read with that
        template&apos;s fields. While you move to a new revision, keep the old form stored as long as old-format
        requests are still coming in. Signers still sign in their own PDF reader; RAPTOR never signs.
      </p>
      {status && !rows.length && <p className="hint">No DD 2875 form is set up for this system yet.</p>}
      {rows.map(({id, template}) => {
        const rowProblems = problems.filter(problem => problem.id === id),
          filename = template?.filename ?? rowProblems[0]?.filename ?? '',
          name = template ? saarTemplateLabel(template) : filename,
          isDefault = !!template && status?.defaultId === template.id;
        return (
          <div key={id} className="saar-template">
            <h3>
              {name}
              {isDefault ? ' (Default)' : ''}
            </h3>
            {template && (
              <div className="audit-summary">
                <span>
                  <b>{isDefault ? 'Default' : 'Stored'}</b>Template\{template.filename}
                </span>
                <span>
                  <b>{new Date(template.saved).toLocaleString()}</b>Saved
                </span>
                <span>
                  <b>{template.sha256.slice(0, 12)}…</b>SHA-256
                </span>
              </div>
            )}
            {template && (
              <ul className="saar-stage-map">
                {saarStageKeys.map(stage => (
                  <li key={stage}>
                    <b>{saarStageLabels[stage]}</b> <span>{template.map[stage] ?? 'Not on this form'}</span>
                  </li>
                ))}
              </ul>
            )}
            {rowProblems.map(problem => (
              <p key={problem.problem} className="restore-warning" role="alert">
                {saarTemplateProblemText(problem)}
              </p>
            ))}
            {canWrite && request && (
              <span className="directory-actions">
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => pick({kind: 'replace', id, name, label: template?.label ?? '', isDefault})}
                >
                  Replace…
                </button>
                {template && !isDefault && (
                  <button type="button" disabled={busy} onClick={() => void chooseDefault(template)}>
                    Make Default
                  </button>
                )}
              </span>
            )}
          </div>
        );
      })}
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
            <button type="button" disabled={busy} onClick={() => pick({kind: 'add'})}>
              {busy && !chosen ? 'Reading…' : 'Add Blank DD 2875…'}
            </button>
          </div>
          {chosen && (
            <>
              <h3>Signature Fields in {chosen.name}</h3>
              {chosen.target.kind === 'replace' && (
                <p className="hint">
                  This replaces {chosen.target.name} only. Copies already added keep the stages recorded for them;
                  copies of open requests on this template that come back later are read with the fields chosen here.
                </p>
              )}
              <p className="hint">
                Choose the signature field each stage signs. Suggestions come from your form&apos;s field names or,
                where a name says nothing (such as Signature13), from the label printed above the field. Each field
                shows its page and printed label when RAPTOR can read them; check each one against the form. Signing
                order follows the form, with Part IV last.
              </p>
              <div className="form-grid">
                <label>
                  <span>Label</span>
                  <input
                    type="text"
                    aria-label="Template Label"
                    placeholder="For example, Current revision"
                    value={label}
                    maxLength={80}
                    onChange={event => setLabel(event.target.value)}
                  />
                </label>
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
                          {saarFieldChoiceLabel(field)}
                        </option>
                      ))}
                    </select>
                  </label>
                ))}
              </div>
              {offerDefault && (
                <label>
                  <input
                    type="checkbox"
                    checked={makeDefault}
                    onChange={event => setMakeDefault(event.target.checked)}
                  />{' '}
                  Use for New Requests
                </label>
              )}
              {mapProblems.length === 0 && (
                <p className="hint">
                  Signing order on this form:{' '}
                  {saarStageOrder(map, fieldNames)
                    .map(stage => saarStageLabels[stage])
                    .join(' → ')}
                  .
                </p>
              )}
              {mapProblems.length > 0 && (
                <ul className="hint">
                  {mapProblems.map(problem => (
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
                  disabled={busy || mapProblems.length > 0}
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
