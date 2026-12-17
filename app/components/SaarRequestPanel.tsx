'use client';

import {useEffect, useRef, useState, type Ref} from 'react';
import type {AccountCreationBatch} from '../application/saar-batch-send';
import type {SaarFormRequest} from '../application/saar-form-setup';
import type {
  SaarCancelChoice,
  saarCancelUser,
  SaarStartIdentity,
  saarRequestAdoption
} from '../application/saar-in-progress-lifecycle';
import type {SaarNextStep} from '../application/saar-next-step';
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
import {useMarkSaved} from './AccessibleModal';
import {DialogMessage, useDialogMessage} from './DialogMessage';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';
import type {SaarAccountCreation} from './useSaarAccountCreation';
import type {OrganizationContact} from '../domain/organization-contacts';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {
  firstSaarDraftForStage,
  lastSaarDraftForStage,
  saarFollowUpDays,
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
const cancelChoices: readonly SaarCancelChoice[] = ['disable', 'delete', 'restart'];
const saars = (count: number) => `${count} SAAR${count === 1 ? '' : 's'}`;

/** The person's name without the Organization, which the panel shows on its own line. */
export const saarPersonName = (request: SaarRequest) =>
  `${request.person.last}, ${request.person.first}${request.person.middle ? ` ${request.person.middle}` : ''}`;

export type SaarRequestPanelProps = {
  request: SaarRequest;
  /** Who the request waits on, worded as the list beside it words it. */
  status: string;
  /** An email went out for this stage and no reply came for the follow-up period. */
  followUpShown: boolean;
  daysAtStage: number;
  next: SaarNextStep;
  send: SaarFormRequest;
  /** The system's DD 2875 templates; absent until the form is read, or when it is missing. */
  templates?: SaarTemplateSet | undefined;
  contacts: readonly OrganizationContact[];
  /** Organizations whose users are not emailed directly; the requester stage suggests the group email. */
  noticePolicies?: readonly OrganizationNoticePolicy[] | undefined;
  systemName: string;
  systemOrganization: string;
  actor: string;
  now: () => Date;
  /** The window's account creation drafts: the Part IV step drafts the one holding this request. */
  accountCreation: SaarAccountCreation;
  /** The window is saving or reading files, so this panel's buttons wait too. */
  windowBusy: boolean;
  headingRef: Ref<HTMLHeadingElement>;
  onBack: () => void;
  /** Saves the changed request and records the audit line. */
  onChange: (request: SaarRequest, audit: string) => Promise<void>;
  onCloseOut: () => void;
  /** Opens the user record (or Add User) with the completed SAAR; absent outside the portable launcher. */
  onFile?: (() => void) | undefined;
  /**
   * The one-time link for an open request started before In Progress users existed and with no user record:
   * Create In Progress User, Use This Record, or why neither is possible.
   */
  adoption?: ReturnType<typeof saarRequestAdoption>;
  onAdopt: (identity: SaarStartIdentity) => void;
  /** The In Progress user record the cancel acts on, if the request has one, and whether it existed before the request. */
  cancelUser?: ReturnType<typeof saarCancelUser>;
  /** Cancels the request with the reason and what happens to its In Progress user record; resolves to whether it was saved. */
  onCancel: (reason: string, choice: SaarCancelChoice) => Promise<boolean>;
};

/**
 * The selected request: who it is for, what it waits on, its one next step, every copy and email in time order, and
 * Cancel Request. RAPTOR reads which mapped signature fields a returned copy has signed and moves the request to the
 * first unsigned stage; it only queues Outlook drafts, which the operator reviews and sends.
 */
export function SaarRequestPanel({
  request,
  status,
  followUpShown,
  daysAtStage,
  next,
  send,
  templates,
  contacts,
  noticePolicies = [],
  systemName,
  systemOrganization,
  actor,
  now,
  accountCreation,
  windowBusy,
  headingRef,
  onBack,
  onChange,
  onCloseOut,
  onFile,
  adoption,
  onAdopt,
  cancelUser,
  onCancel
}: SaarRequestPanelProps) {
  const waiting: SaarStageKey = request.stage === 'complete' ? 'accountCreated' : request.stage;
  // A follow-up goes to whoever got the last email for the stage the request waits on; otherwise the usual suggestion.
  const suggested = (stage: SaarStageKey) =>
    (stage === request.stage ? lastSaarDraftForStage(request)?.to : undefined) ||
    suggestedSaarRecipient(request, stage, contacts, systemOrganization, noticePolicies);
  // The next step's To, and the stage and To under "Email a different signature…".
  const [to, setTo] = useState(() => suggested(waiting)),
    [otherStage, setOtherStage] = useState<SaarStageKey>(waiting),
    [otherTo, setOtherTo] = useState(() => suggested(waiting)),
    // Which button is working, so only that one says so.
    [busy, setBusy] = useState<'' | 'draft' | 'other' | 'batch' | 'copy' | 'view'>(''),
    [message, showMessage] = useDialogMessage(),
    [cancelling, setCancelling] = useState<string>(),
    [cancelChoice, setCancelChoice] = useState<SaarCancelChoice>('disable');
  const [seenStage, setSeenStage] = useState(request.stage);
  if (seenStage !== request.stage) {
    setSeenStage(request.stage);
    setTo(suggested(waiting));
    setOtherStage(waiting);
    setOtherTo(suggested(waiting));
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
    cancelRow = useRef<HTMLDivElement>(null),
    cancelReason = useRef<HTMLInputElement>(null),
    cancelOpener = useRef<HTMLButtonElement>(null),
    markSaved = useMarkSaved(),
    label = saarRequestLabel(request),
    last = lastSaarDraftForStage(request),
    open = request.status === 'open',
    off = !!busy || windowBusy,
    // Without a readable form nothing can be drafted or read; the window's form line says why.
    formMissing = !templates;
  // Whose contacts a stage's signer is chosen from: Part IV goes to the delegated organization or the system owner's
  // organization; every other stage is signed in the person's own organization.
  const signerOrganizationFor = (stage: SaarStageKey) =>
    stage === 'accountCreated'
      ? (request.delegatedTo?.organization ?? systemOrganization)
      : request.person.organization;
  // The button names the signature the email asks for, with the stage's full label: the recipient comes from the
  // stage's contact position, which may be the sponsor or the PM rather than a supervisor or an owner.
  const draftLabel = (stage: SaarStageKey, followUp: boolean) =>
    stage === 'accountCreated'
      ? followUp
        ? 'Draft Account Creation Follow-up'
        : request.delegatedTo
          ? `Draft Email to ${request.delegatedTo.organization} for Account Creation`
          : 'Draft Account Creation Email'
      : `${followUp ? 'Draft Follow-up' : 'Draft Email'} for ${saarStageLabels[stage]} signature`;
  const batchLabel = (batch: AccountCreationBatch, followUp: boolean) =>
    followUp
      ? `Draft Follow-up (${saars(batch.requests.length)})`
      : batch.delegated
        ? `Draft Email to ${batch.organization} for Account Creation (${saars(batch.requests.length)})`
        : `Draft Account Creation Email (${saars(batch.requests.length)})`;
  const run = async (kind: Exclude<typeof busy, ''>, work: () => Promise<string>) => {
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
  const draft = (stage: SaarStageKey, address: string, kind: 'draft' | 'other') =>
    run(kind, async () => {
      if (!templates) throw new Error("Set up this system's DD 2875 form in System Tools > DD 2875 Form first.");
      const followUp = !!firstSaarDraftForStage(request, stage);
      // A field name is given only when the request's template is known; the attached blank is always the default.
      const template = known ? known.template : await requestSaarTemplate(send, request, templates);
      if (template && !template.map[stage])
        throw new Error(
          `${saarTemplateLabel(template)} has no ${saarStageLabels[stage]} signature. Choose another signature.`
        );
      const receipt = await openSaarDraft(send, request, stage, address, systemName, template?.map[stage]),
        at = now().toISOString(),
        latestCopy = request.copies.at(-1),
        blank = defaultSaarTemplate(templates),
        attached = latestCopy
          ? `copy ${latestCopy.filename}`
          : `the blank DD 2875${blank ? ` (Template\\${blank.filename})` : ''}`;
      await onChange(
        withSaarDraft(request, stage, address, at, actor),
        `SAAR DRAFT PREPARED: ${label}; ${saarStageLabels[stage]}${followUp ? '; follow-up' : ''}; to ${address.trim().toLowerCase()}; attached ${attached}${receipt.operationId ? `; operation ${receipt.operationId}` : ''}`
      );
      return `${followUp ? 'Follow-up draft' : 'Outlook draft'} queued to ${address.trim()} with ${attached} attached. Review and send it from Outlook.`;
    });
  const draftBatch = (batch: AccountCreationBatch, followUp: boolean) =>
    run('batch', () => accountCreation.prepare(batch, followUp));
  const addCopy = (file: File | undefined) => {
    if (input.current) input.current.value = '';
    if (!file) return;
    void run('copy', async () => {
      if (!templates) throw new Error("Set up this system's DD 2875 form in System Tools > DD 2875 Form first.");
      const read = await readReturnedSaarCopy(new Uint8Array(await file.arrayBuffer()), templates, request);
      assertNotOlderCopy(request, read);
      const stored = await storeSaarCopy(send, request, read.bytes),
        at = now().toISOString(),
        changed = withReturnedSaarCopy(request, stored, read, at, actor);
      const signed =
        changed.copies
          .at(-1)!
          .signedStages.map(item => saarStageLabels[item])
          .join(', ') || 'no mapped signature';
      const waitingNow =
        changed.stage === 'complete' ? 'ready to close out' : `waiting on ${saarStageLabels[changed.stage]}`;
      await onChange(
        changed,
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
  // The confirmation takes the keyboard to its reason; Keep Request hands it back to Cancel Request….
  const confirming = cancelling !== undefined,
    wasConfirming = useRef(false);
  useEffect(() => {
    if (confirming) cancelReason.current?.focus();
    else if (wasConfirming.current) cancelOpener.current?.focus();
    wasConfirming.current = confirming;
  }, [confirming]);
  const keepRequest = () => {
    markSaved(cancelRow.current);
    setCancelling(undefined);
  };
  const confirmCancel = async () => {
    if (cancelling === undefined) return;
    if (await onCancel(cancelling, cancelChoice)) {
      markSaved(cancelRow.current);
      setCancelling(undefined);
    }
  };
  // The To field and its Organization contacts list, for the next step's single-request draft.
  const recipient = (
    value: string,
    change: (value: string) => void,
    stage: SaarStageKey,
    name: string,
    purpose: string
  ) => (
    <>
      <label>
        <span>To</span>
        <input
          type="email"
          aria-label={name}
          value={value}
          maxLength={254}
          disabled={off}
          onChange={event => change(event.target.value)}
        />
      </label>
      <OrganizationRecipientPicker
        contacts={contacts}
        noticePolicies={noticePolicies}
        organization={signerOrganizationFor(stage)}
        purpose={purpose}
        disabled={off}
        onPick={change}
      />
    </>
  );
  const addCopyButton = (primary: boolean) => (
    <>
      <input
        ref={input}
        type="file"
        accept="application/pdf,.pdf"
        aria-label={`Add Signed Copy for ${label}`}
        disabled={off || formMissing}
        hidden
        onChange={event => addCopy(event.target.files?.[0])}
      />
      <button
        type="button"
        className={primary ? 'primary' : undefined}
        disabled={off || formMissing}
        aria-describedby={formMissing ? 'saar-form-problem' : undefined}
        onClick={() => input.current?.click()}
      >
        {busy === 'copy' ? 'Adding…' : 'Add Signed Copy…'}
      </button>
    </>
  );
  const draftButton = (stage: SaarStageKey, followUp: boolean, primary: boolean) => (
    <button
      type="button"
      className={primary ? 'primary' : undefined}
      disabled={off || formMissing || !to.trim()}
      aria-describedby={formMissing ? 'saar-form-problem' : undefined}
      onClick={() => void draft(stage, to, 'draft')}
    >
      {busy === 'draft' ? 'Preparing…' : draftLabel(stage, followUp)}
    </button>
  );
  const stepTo = (stage: SaarStageKey) =>
    recipient(to, setTo, stage, `Signer email for ${label}`, `the signer of ${label}`);
  const step = (() => {
    switch (next.kind) {
      case 'ended':
        return null;
      case 'closeOut':
        return (
          <>
            <p className="hint">The completed SAAR is filed on the user record.</p>
            <div className="directory-actions">
              <button type="button" className="primary" disabled={off} onClick={onCloseOut}>
                Close Out
              </button>
              {addCopyButton(false)}
            </div>
          </>
        );
      case 'file':
        return (
          <>
            <p className="hint">
              File the completed SAAR on the user record. Saving it there brings you back here; the request closes once
              the filed SAAR is on the record.
            </p>
            <div className="directory-actions">
              {onFile && (
                <button type="button" className="primary" disabled={off} onClick={onFile}>
                  {next.userRecord ? 'File on User Record…' : 'Add User and File SAAR…'}
                </button>
              )}
              {addCopyButton(false)}
            </div>
          </>
        );
      case 'noCompletedCopy':
        return (
          <>
            <p className="hint">No stored copy has the Part IV &quot;Created By&quot; signature.</p>
            <div className="directory-actions">{addCopyButton(false)}</div>
          </>
        );
      case 'accountCreationBatch': {
        const {batch, followUp} = next,
          others = batch.requests.filter(item => item.id !== request.id).map(saarRequestLabel),
          address = accountCreation.toFor(batch, followUp);
        return (
          <>
            <p className="hint">
              {others.length
                ? `Goes in one email with: ${others.join('; ')}. The To below is used for every SAAR in it.`
                : 'This email carries only this SAAR.'}
            </p>
            <div className="directory-actions">
              {/* The To lives on in the SAAR Requests window when this step goes, so it never counts as unsaved. */}
              <label data-ignore-unsaved>
                <span>To</span>
                <input
                  type="email"
                  aria-label={`${followUp ? 'Follow-up' : 'Account creator'} email for ${label}`}
                  placeholder="Who creates these accounts"
                  value={address}
                  maxLength={254}
                  disabled={off}
                  onChange={event => accountCreation.setToFor(batch, followUp, event.target.value)}
                />
              </label>
              <OrganizationRecipientPicker
                contacts={contacts}
                noticePolicies={noticePolicies}
                organization={batch.organization}
                purpose={`the ${followUp ? 'follow-up' : 'account creation draft'} for ${label}`}
                disabled={off}
                onPick={email => accountCreation.setToFor(batch, followUp, email)}
              />
            </div>
            <div className="directory-actions">
              <button
                type="button"
                className="primary"
                disabled={off || formMissing || !address.trim()}
                aria-describedby={formMissing ? 'saar-form-problem' : undefined}
                onClick={() => void draftBatch(batch, followUp)}
              >
                {busy === 'batch' ? 'Preparing…' : batchLabel(batch, followUp)}
              </button>
              {addCopyButton(false)}
            </div>
          </>
        );
      }
      case 'draft':
        return (
          <>
            <div className="directory-actions">{stepTo(next.stage)}</div>
            <div className="directory-actions">
              {draftButton(next.stage, next.followUp, true)}
              {addCopyButton(false)}
            </div>
          </>
        );
      case 'addCopy':
        return (
          <>
            {next.followUpStage && <div className="directory-actions">{stepTo(next.followUpStage)}</div>}
            <div className="directory-actions">
              {addCopyButton(true)}
              {next.followUpStage && draftButton(next.followUpStage, true, false)}
            </div>
          </>
        );
    }
  })();
  const history = [
    ...request.copies.map(copy => ({
      at: copy.received,
      key: `copy:${copy.filename}`,
      copy: copy.filename,
      text: `Copy ${copy.filename} added by ${copy.receivedBy}: signed ${copy.signedStages.map(item => saarStageLabels[item]).join(', ') || 'nothing mapped'}`
    })),
    ...request.drafts.map((item, index) => ({
      at: item.at,
      key: `draft:${index}`,
      copy: undefined,
      text: `Draft to ${item.to} for ${saarStageLabels[item.stage]} by ${item.by}`
    }))
  ].sort((left, right) => Date.parse(left.at) - Date.parse(right.at));
  return (
    <div className="saar-request-panel">
      <button type="button" onClick={onBack}>
        Back to Overview
      </button>
      <h3 ref={headingRef} tabIndex={-1}>
        {saarPersonName(request)}
      </h3>
      <p className="hint">
        {request.person.organization} · {request.person.email} · {request.person.designation}
        {request.userId ? '' : ' · New person (no user record)'}
      </p>
      {adoption &&
        ('problem' in adoption ? (
          <p className="hint">{adoption.problem}</p>
        ) : (
          <div className="directory-actions">
            <button
              type="button"
              disabled={off}
              title="Links this request to a user record so documents can be filed while the account is created"
              onClick={() => onAdopt(adoption.identity)}
            >
              {adoption.label}
            </button>
          </div>
        ))}
      <p className="hint">
        {request.accountType}
        {request.privilegedTypes.length ? ` (${request.privilegedTypes.join(', ')})` : ''} · Account created by{' '}
        {request.delegatedTo
          ? `${request.delegatedTo.organization} (account creator: ${request.delegatedTo.email})`
          : 'the system owner'}
      </p>
      <p className="hint">
        Started {new Date(request.created).toLocaleDateString()} by {request.createdBy}
      </p>
      <div className="saar-panel-section">
        {open ? (
          <p>
            <b>{status}</b> · {daysAtStage} day{daysAtStage === 1 ? '' : 's'} at this stage
            {followUpShown && (
              <>
                {' '}
                <small
                  className="saar-follow-up"
                  title={`No reply for ${saarFollowUpDays} days or more since the last email for this stage`}
                >
                  Follow Up
                </small>
              </>
            )}
          </p>
        ) : (
          <p>
            <b>{request.status === 'closed' ? 'Closed' : 'Cancelled'}</b>
            {request.ended ? ` ${new Date(request.ended).toLocaleDateString()}` : ''}
            {request.endedBy ? ` by ${request.endedBy}` : ''}
            {request.endReason ? `: ${request.endReason}` : ''}
          </p>
        )}
        {open && request.stage === 'accountCreated' && (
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
        <DialogMessage message={message} />
        {step}
        {open && request.stage !== 'complete' && (
          <details className="saar-other-signature">
            <summary>Email a different signature…</summary>
            <div className="directory-actions">
              <label>
                <span>Signature</span>
                <select
                  aria-label={`Signature to email for ${label}`}
                  value={otherStage}
                  disabled={off}
                  onChange={event => {
                    const stage = event.target.value as SaarStageKey;
                    setOtherStage(stage);
                    setOtherTo(suggested(stage));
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
              {recipient(
                otherTo,
                setOtherTo,
                otherStage,
                `Email for the ${saarStageLabels[otherStage]} signature of ${label}`,
                `the ${saarStageLabels[otherStage]} signer of ${label}`
              )}
              <button
                type="button"
                disabled={off || formMissing || !otherTo.trim()}
                aria-describedby={formMissing ? 'saar-form-problem' : undefined}
                onClick={() => void draft(otherStage, otherTo, 'other')}
              >
                {busy === 'other'
                  ? 'Preparing…'
                  : draftLabel(otherStage, !!firstSaarDraftForStage(request, otherStage))}
              </button>
            </div>
          </details>
        )}
      </div>
      {history.length > 0 && (
        <div className="saar-panel-section">
          <h4>History</h4>
          <ul className="saar-history">
            {history.map(item => (
              <li key={item.key}>
                {new Date(item.at).toLocaleString()}: {item.text}
                {/* A closed request's copies may already be removed, so only an open one offers them. */}
                {item.copy && open && (
                  <>
                    {' '}
                    <button
                      type="button"
                      className="link-button"
                      aria-label={`Open copy ${item.copy}`}
                      disabled={off}
                      onClick={() => void view(item.copy)}
                    >
                      Open
                    </button>
                  </>
                )}
              </li>
            ))}
          </ul>
        </div>
      )}
      {open && (
        <div className="saar-panel-section">
          {cancelling === undefined ? (
            <button
              ref={cancelOpener}
              type="button"
              disabled={off}
              onClick={() => {
                markSaved(cancelRow.current);
                setCancelling('');
                setCancelChoice('disable');
              }}
            >
              Cancel Request…
            </button>
          ) : (
            <div className="saar-cancel" ref={cancelRow} role="group" aria-label="Cancel this request?">
              <p>
                <b>Cancel this request?</b>
              </p>
              <p className="hint" id="saar-cancel-effect">
                Cancelling ends the request; it cannot be reopened. Its in-progress copies are removed later from{' '}
                <code>System\SAAR In Progress</code>.
              </p>
              {cancelUser &&
                (cancelUser.adopted ? (
                  <p className="hint">The user record existed before this request and returns to Active.</p>
                ) : cancelUser.documents ? (
                  <label>
                    <small>
                      The In Progress user record holds {cancelUser.documents} document
                      {cancelUser.documents === 1 ? '' : 's'}.
                    </small>
                    <select
                      aria-label={`What happens to ${cancelUser.user.last}, ${cancelUser.user.first}'s In Progress user record`}
                      value={cancelChoice}
                      onChange={event =>
                        setCancelChoice(cancelChoices.find(item => item === event.target.value) ?? 'disable')
                      }
                    >
                      <option value="disable">Keep as Disabled</option>
                      <option value="delete">Delete the user record</option>
                      <option value="restart">Keep it and start a new request</option>
                    </select>
                  </label>
                ) : (
                  <p className="hint">The In Progress user record holds no documents and is removed.</p>
                ))}
              <div className="directory-actions">
                <input
                  ref={cancelReason}
                  aria-label={`Reason for cancelling ${label}`}
                  aria-describedby="saar-cancel-effect"
                  placeholder="Reason"
                  value={cancelling}
                  maxLength={500}
                  onChange={event => setCancelling(event.target.value)}
                />
                <button type="button" disabled={off} onClick={keepRequest}>
                  Keep Request
                </button>
                <button
                  type="button"
                  className="danger-button"
                  disabled={off || !cancelling.trim()}
                  onClick={() => void confirmCancel()}
                >
                  {cancelChoice === 'delete' && cancelUser?.documents && !cancelUser.adopted
                    ? 'Cancel Request and Delete User'
                    : 'Cancel Request'}
                </button>
              </div>
            </div>
          )}
        </div>
      )}
    </div>
  );
}
