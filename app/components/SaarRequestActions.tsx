'use client';

import {useEffect, useRef, useState} from 'react';
import type {SaarFormRequest} from '../application/saar-form-setup';
import {
  assertNotOlderCopy,
  openSaarDraft,
  readReturnedSaarCopy,
  readSaarCopy,
  requestSaarTemplate,
  saarTemplateAudit,
  saarTemplateMessage,
  storeSaarCopy,
  suggestedSaarRecipient,
  withReturnedSaarCopy,
  withSaarDraft
} from '../application/saar-routing';
import {DialogMessage, useDialogMessage} from './DialogMessage';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';
import type {OrganizationContact} from '../domain/organization-contacts';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {
  firstSaarDraftForStage,
  lastSaarDraftForStage,
  saarRequestLabel,
  type SaarRequest
} from '../domain/saar-requests';
import {saarStageKeys, saarStageLabels, type SaarStageKey} from '../domain/saar-stages';
import {
  defaultSaarTemplate,
  saarTemplateLabel,
  type SaarTemplate,
  type SaarTemplateSet
} from '../domain/saar-templates';

const failure = (caught: unknown, fallback: string) => (caught instanceof Error ? caught.message : fallback);

export type SaarRequestActionsProps = {
  request: SaarRequest;
  send: SaarFormRequest;
  /** The system's DD 2875 templates; absent until one is set up in System Tools. */
  templates?: SaarTemplateSet | undefined;
  contacts: readonly OrganizationContact[];
  /** Organizations whose users are not emailed directly; the requester stage suggests the group email. */
  noticePolicies?: readonly OrganizationNoticePolicy[] | undefined;
  systemName: string;
  systemOrganization: string;
  actor: string;
  now: () => Date;
  /** Saves the changed request and records the audit line. */
  onChange: (request: SaarRequest, audit: string) => Promise<void>;
};

/**
 * One open request's routing: open an Outlook draft to the next signer with the form attached, and add a copy a signer
 * returned. RAPTOR reads which mapped signature fields are signed and moves the request to the first unsigned stage.
 */
export function SaarRequestActions({
  request,
  send,
  templates,
  contacts,
  noticePolicies = [],
  systemName,
  systemOrganization,
  actor,
  now,
  onChange
}: SaarRequestActionsProps) {
  const waiting: SaarStageKey = request.stage === 'complete' ? 'accountCreated' : request.stage;
  const [stage, setStage] = useState<SaarStageKey>(waiting),
    [to, setTo] = useState(() =>
      suggestedSaarRecipient(request, waiting, contacts, systemOrganization, noticePolicies)
    ),
    // Which button is working, so only that one says so.
    [busy, setBusy] = useState<'' | 'draft' | 'copy' | 'view'>(''),
    [message, showMessage] = useDialogMessage();
  const [seenStage, setSeenStage] = useState(request.stage);
  if (seenStage !== request.stage) {
    setSeenStage(request.stage);
    setStage(waiting);
    setTo(suggestedSaarRecipient(request, waiting, contacts, systemOrganization, noticePolicies));
  }
  // The request's template: the one its latest copy matches, or the default before any copy is back. Only a request
  // with a copy on a system keeping several templates needs its copy read; requestSaarTemplate reads one at a time.
  const latestSha = request.copies.at(-1)?.sha256,
    needsCopy = !!templates && !!latestSha && templates.templates.length > 1,
    [resolved, setResolved] = useState<{key: string; template?: SaarTemplate | undefined}>(),
    latest = useRef({send, request});
  useEffect(() => {
    latest.current = {send, request};
  });
  useEffect(() => {
    let active = true;
    if (!templates || !needsCopy) return;
    const key = latestSha ?? '';
    void requestSaarTemplate(latest.current.send, latest.current.request, templates).then(template => {
      if (active) setResolved({key, template});
    });
    return () => {
      active = false;
    };
  }, [latestSha, templates, needsCopy]);
  const known = !templates
      ? undefined
      : !needsCopy
        ? {template: templates.templates.length === 1 ? templates.templates[0] : defaultSaarTemplate(templates)}
        : resolved?.key === latestSha
          ? resolved
          : undefined,
    // Until a copy is read, the stage list follows the default template.
    map = known ? known.template?.map : templates && defaultSaarTemplate(templates)?.map;
  const input = useRef<HTMLInputElement>(null),
    label = saarRequestLabel(request),
    followUp = !!firstSaarDraftForStage(request, stage),
    last = lastSaarDraftForStage(request),
    // Whose contacts the stage's signer is chosen from: Part IV goes to the delegated organization or the system
    // owner's organization; every other stage is signed in the person's own organization.
    signerOrganization =
      stage === 'accountCreated'
        ? (request.delegatedTo?.organization ?? systemOrganization)
        : request.person.organization;
  const handOff = stage === 'accountCreated' && request.stage === 'accountCreated';
  // The button names the signature the email asks for, with the stage's full label: the recipient comes from the
  // stage's contact position, which may be the sponsor or the PM rather than a supervisor or an owner.
  const draftLabel =
    stage === 'accountCreated'
      ? followUp
        ? 'Draft Account Creation Follow-up'
        : request.delegatedTo
          ? `Draft Email to ${request.delegatedTo.organization} for Account Creation`
          : 'Draft Account Creation Email'
      : `${followUp ? 'Draft Follow-up' : 'Draft Email'} for ${saarStageLabels[stage]} signature`;
  const run = async (kind: 'draft' | 'copy' | 'view', work: () => Promise<string>) => {
    setBusy(kind);
    showMessage('');
    try {
      showMessage(await work());
    } catch (caught) {
      showMessage(failure(caught, 'The SAAR request could not be updated.'), 'error');
    } finally {
      setBusy('');
    }
  };
  // Without a readable form nothing can be drafted or read; the window's form line says why.
  const formMissing = !templates;
  const draft = () =>
    run('draft', async () => {
      if (!templates) throw new Error("Set up this system's DD 2875 form in System Tools > DD 2875 Form first.");
      // A field name is given only when the request's template is known; the attached blank is always the default.
      const template = known ? known.template : await requestSaarTemplate(send, request, templates);
      if (template && !template.map[stage])
        throw new Error(
          `${saarTemplateLabel(template)} has no ${saarStageLabels[stage]} signature. Choose another stage.`
        );
      const receipt = await openSaarDraft(send, request, stage, to, systemName, template?.map[stage]),
        at = now().toISOString(),
        latestCopy = request.copies.at(-1),
        blank = defaultSaarTemplate(templates),
        attached = latestCopy
          ? `copy ${latestCopy.filename}`
          : `the blank DD 2875${blank ? ` (Template\\${blank.filename})` : ''}`;
      await onChange(
        withSaarDraft(request, stage, to, at, actor),
        `SAAR DRAFT PREPARED: ${label}; ${saarStageLabels[stage]}${followUp ? '; follow-up' : ''}; to ${to.trim().toLowerCase()}; attached ${attached}${receipt.operationId ? `; operation ${receipt.operationId}` : ''}`
      );
      return `${followUp ? 'Follow-up draft' : 'Outlook draft'} queued to ${to.trim()} with ${attached} attached. Review and send it from Outlook.`;
    });
  const addCopy = (file: File | undefined) => {
    if (input.current) input.current.value = '';
    if (!file) return;
    void run('copy', async () => {
      if (!templates) throw new Error("Set up this system's DD 2875 form in System Tools > DD 2875 Form first.");
      const read = await readReturnedSaarCopy(new Uint8Array(await file.arrayBuffer()), templates, request);
      assertNotOlderCopy(request, read);
      const stored = await storeSaarCopy(send, request, read.bytes),
        at = now().toISOString(),
        next = withReturnedSaarCopy(request, stored, read, at, actor);
      const signed =
        next.copies
          .at(-1)!
          .signedStages.map(item => saarStageLabels[item])
          .join(', ') || 'no mapped signature';
      const waitingNow = next.stage === 'complete' ? 'ready to close out' : `waiting on ${saarStageLabels[next.stage]}`;
      await onChange(
        next,
        `SAAR COPY ADDED: ${label}; ${file.name.slice(0, 120)} stored as ${stored.filename}; SHA-256 ${stored.sha256}; signed: ${signed}; now ${waitingNow}${saarTemplateAudit(read)}`
      );
      return `${file.name} is stored as copy ${stored.filename}. Signed: ${signed}. The request is ${waitingNow}.${saarTemplateMessage(read)}`;
    });
  };
  const view = (filename: string) =>
    run('view', async () => {
      const bytes = await readSaarCopy(send, request, filename),
        url = URL.createObjectURL(new Blob([bytes as BlobPart], {type: 'application/pdf'}));
      window.open(url, '_blank', 'noopener');
      setTimeout(() => URL.revokeObjectURL(url), 60_000);
      return `Copy ${filename} opened.`;
    });
  return (
    <div className="saar-request-actions">
      <DialogMessage message={message} />
      {handOff && (
        <p className="hint">
          Every approval is signed.{' '}
          {request.delegatedTo
            ? `${request.delegatedTo.organization} creates the account and returns the completed SAAR.`
            : 'The account creator signs Part IV "Created By" and returns it.'}
        </p>
      )}
      {last && (
        <p className="hint">
          {last.stage === 'accountCreated'
            ? 'Last account creation email'
            : `Last email for ${saarStageLabels[last.stage]} signature`}
          : {new Date(last.at).toLocaleDateString()} to {last.to}.
        </p>
      )}
      <div className="directory-actions">
        {request.stage !== 'complete' && (
          <>
            <label>
              <span>Stage</span>
              <select
                aria-label={`Stage to route for ${label}`}
                value={stage}
                disabled={!!busy}
                onChange={event => {
                  const next = event.target.value as SaarStageKey;
                  setStage(next);
                  setTo(suggestedSaarRecipient(request, next, contacts, systemOrganization, noticePolicies));
                }}
              >
                {saarStageKeys
                  .filter(key => !map || !!map[key])
                  .map(key => (
                    <option key={key} value={key}>
                      {saarStageLabels[key]}
                    </option>
                  ))}
              </select>
            </label>
            <label>
              <span>To</span>
              <input
                type="email"
                aria-label={`Signer email for ${label}`}
                value={to}
                maxLength={254}
                disabled={!!busy}
                onChange={event => setTo(event.target.value)}
              />
            </label>
            <OrganizationRecipientPicker
              contacts={contacts}
              noticePolicies={noticePolicies}
              organization={signerOrganization}
              purpose={`the signer of ${label}`}
              disabled={!!busy}
              onPick={setTo}
            />
            <button
              type="button"
              className={handOff ? 'primary' : undefined}
              disabled={!!busy || formMissing || !to.trim()}
              aria-describedby={formMissing ? 'saar-form-problem' : undefined}
              onClick={() => void draft()}
            >
              {busy === 'draft' ? 'Preparing…' : draftLabel}
            </button>
          </>
        )}
        <input
          ref={input}
          type="file"
          accept="application/pdf,.pdf"
          aria-label={`Add Signed Copy for ${label}`}
          disabled={!!busy || formMissing}
          hidden
          onChange={event => addCopy(event.target.files?.[0])}
        />
        <button
          type="button"
          disabled={!!busy || formMissing}
          aria-describedby={formMissing ? 'saar-form-problem' : undefined}
          onClick={() => input.current?.click()}
        >
          {busy === 'copy' ? 'Adding…' : 'Add Signed Copy…'}
        </button>
      </div>
      {(request.copies.length > 0 || request.drafts.length > 0) && (
        <details>
          <summary>
            History ({request.copies.length} cop{request.copies.length === 1 ? 'y' : 'ies'}, {request.drafts.length}{' '}
            draft{request.drafts.length === 1 ? '' : 's'})
          </summary>
          <ul>
            {request.copies.map(copy => (
              <li key={copy.filename}>
                <button type="button" disabled={!!busy} onClick={() => void view(copy.filename)}>
                  Open copy {copy.filename}
                </button>
              </li>
            ))}
            {[
              ...request.copies.map(copy => ({
                at: copy.received,
                text: `Copy ${copy.filename} added by ${copy.receivedBy}: signed ${copy.signedStages.map(item => saarStageLabels[item]).join(', ') || 'nothing mapped'}`
              })),
              ...request.drafts.map(item => ({
                at: item.at,
                text: `Draft to ${item.to} for ${saarStageLabels[item.stage]} by ${item.by}`
              }))
            ]
              .sort((left, right) => Date.parse(left.at) - Date.parse(right.at))
              .map((item, index) => (
                <li key={index}>
                  {new Date(item.at).toLocaleString()}: {item.text}
                </li>
              ))}
          </ul>
        </details>
      )}
    </div>
  );
}
