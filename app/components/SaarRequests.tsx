'use client';

import {Fragment, useEffect, useMemo, useRef, useState} from 'react';
import {readSaarTemplates, type SaarFormRequest} from '../application/saar-form-setup';
import {rememberSaarTemplateNames} from '../application/saar-template-names';
import {ingestedSaarCandidates, linkIngestedSaars, saarRequestUser} from '../application/saar-ingest-link';
import {readReceivedSaar, startFromReceivedSaar, type ReceivedSaar} from '../application/saar-received';
import {
  closeSaarRequest,
  completedSaarCopy,
  completedSaarHandoffName,
  saarCloseOutEvidence
} from '../application/saar-closeout';
import {readSaarCopy} from '../application/saar-routing';
import type {SaarBatchSaves} from '../application/saar-batch-audit';
import {addReturnedSaars, maxReturnedSaarBatch, type ReturnedSaarOutcome} from '../application/saar-batch-returns';
import {
  maxReceivedSaarBatch,
  readReceivedSaarBatch,
  startReceivedSaarBatch,
  type ReceivedSaarOutcome,
  type ReceivedSaarRow
} from '../application/saar-batch-intake';
import {SaarAccountCreationDrafts} from './SaarAccountCreationDrafts';
import {SaarBatchIntake} from './SaarBatchIntake';
import {SaarRequestActions} from './SaarRequestActions';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';
import {
  cancelSaarRequest,
  createSaarRequest,
  daysAtSaarStage,
  delegationEmailFor,
  firstSaarDraftForStage,
  lastSaarDraftForStage,
  newSaarRequestProblems,
  saarFollowUpDays,
  saarFollowUpDue,
  saarQueueSummary,
  saarRequestLabel,
  saarRequestWaitingOn,
  type NewSaarRequest,
  type SaarDesignationCode,
  type SaarRequest
} from '../domain/saar-requests';
import {saarStageLabels} from '../domain/saar-stages';
import {saarTemplateProblemText, type SaarTemplateSet} from '../domain/saar-templates';
import type {SystemRecord, UserRecord} from '../domain/tracker-models';
import {DialogMessage, type DialogMessageState} from './DialogMessage';
import {useMarkSaved} from './AccessibleModal';

const failure = (caught: unknown, fallback: string) => (caught instanceof Error ? caught.message : fallback);
const designations: SaarDesignationCode[] = ['MIL', 'CIV', 'CTR'];
/** What a system with no readable DD 2875 form cannot do: the SAAR file buttons and the signer drafts need the form. */
const formUnreadEffect =
  'Until then RAPTOR cannot read signed SAARs or draft any SAAR email; you can still start a request.';
const blank: NewSaarRequest = {
  person: {last: '', first: '', middle: '', organization: '', email: '', designation: '' as SaarDesignationCode},
  accountType: 'General',
  privilegedTypes: [],
  justification: ''
};

export type SaarRequestsProps = {
  system: SystemRecord;
  users: readonly UserRecord[];
  canWrite: boolean;
  actor: string;
  /**
   * Saves the system's whole request list and records the audit line. With deferred, the save stays local and the
   * audit line goes into deferred, for onAuditBatch to write with the rest of a batch.
   */
  onSave: (requests: SaarRequest[], audit: string, deferred?: string[]) => Promise<void>;
  /** Writes the audit lines a batch gathered, in one write. */
  onAuditBatch: (lines: string[]) => Promise<void>;
  now?: (() => Date) | undefined;
  newId?: (() => string) | undefined;
  /** Launcher access for routing and returned copies; absent outside the portable launcher. */
  send?: SaarFormRequest | undefined;
  /** Reads a filed evidence file, so SAARs that Sync, Outlook intake or a manual add brought in can be linked. */
  readEvidence?: ((path: string, name: string) => Promise<Uint8Array>) | undefined;
  /** Opens the user's update (or Add User for a new person) with the completed SAAR, so it is filed under the usual evidence rules. */
  onFileCompletedSaar?: ((requestId: string, userId: string | undefined, file: File) => void) | undefined;
  /** The request whose completed SAAR the operator just filed through File on User Record: it is closed as this window opens. */
  closeAfterFiling?: string | undefined;
  onCloseAfterFilingUsed?: (() => void) | undefined;
};

/**
 * User Administration > SAAR Requests. Lists every SAAR request with the stage it waits on and for how long. Full Access
 * starts a request for an existing user or a new person, says whether the system owner or a delegated organization
 * creates the account, and cancels a request with a reason. Read-Only Access sees the list only.
 */
export function SaarRequests({
  system,
  users,
  canWrite,
  actor,
  onSave,
  onAuditBatch,
  now = () => new Date(),
  newId = () => crypto.randomUUID(),
  send,
  readEvidence,
  onFileCompletedSaar,
  closeAfterFiling,
  onCloseAfterFilingUsed
}: SaarRequestsProps) {
  // Every usable DD 2875 template; absent until at least one is set up, which gates the SAAR file buttons.
  const [templates, setTemplates] = useState<SaarTemplateSet>(),
    [formProblem, setFormProblem] = useState(''),
    [templateProblems, setTemplateProblems] = useState<string[]>([]),
    latestSend = useRef(send);
  useEffect(() => {
    latestSend.current = send;
  });
  useEffect(() => {
    let active = true;
    const send = latestSend.current;
    if (!send || !canWrite) return;
    // One stored template is matched by its map alone, so its blank is not downloaded here.
    readSaarTemplates(send, {readSingleBlank: false}).then(
      read => {
        if (!active) return;
        const problems = read.problems.map(saarTemplateProblemText);
        // Sync recognizes a returned blank form by these names without reading the template list itself.
        rememberSaarTemplateNames(
          system.id,
          read.templates.map(template => template.filename)
        );
        if (read.templates.length) {
          setTemplates({templates: read.templates, defaultId: read.defaultId});
          setTemplateProblems(problems);
        } else
          setFormProblem(
            [
              ...problems,
              `This system has no ${problems.length ? 'usable ' : ''}DD 2875 form. Set it up in System Tools > DD 2875 Form. ${formUnreadEffect}`
            ].join(' ')
          );
      },
      caught => {
        // A failed read is not a missing form: the form may well be set up, so the line says what failed and how to retry.
        if (active)
          setFormProblem(
            `${failure(caught, 'The DD 2875 form status could not be read.')} ${formUnreadEffect} Close and reopen SAAR Requests to try again.`
          );
      }
    );
    return () => {
      active = false;
    };
  }, [system.id, canWrite]);
  const requests = useMemo(() => system.saarRequests ?? [], [system.saarRequests]);
  // Batches save each row locally and write their audit lines in chunks of ten. The copies of ended requests are
  // removed by the launcher after a Session Commit publishes the record, never from here.
  const batchSaves: SaarBatchSaves = {save: onSave, auditBatch: onAuditBatch};
  const [received, setReceived] = useState<ReceivedSaar & {filename: string}>(),
    receivedInput = useRef<HTMLInputElement>(null);
  const returnedInput = useRef<HTMLInputElement>(null),
    [returnedOutcomes, setReturnedOutcomes] = useState<ReturnedSaarOutcome[]>();
  // Many returned SAARs at once: each is matched to its person's open request by the email on the form.
  const pickReturned = (list: FileList | null) => {
    const files = [...(list ?? [])];
    if (returnedInput.current) returnedInput.current.value = '';
    if (!files.length || !send || !templates) return;
    void (async () => {
      setBusy(true);
      clearResult();
      try {
        if (files.length > maxReturnedSaarBatch)
          throw new Error(`Choose up to ${maxReturnedSaarBatch} SAARs at a time.`);
        const read = await Promise.all(
          files.map(async file => ({name: file.name, bytes: new Uint8Array(await file.arrayBuffer())}))
        );
        const result = await addReturnedSaars(send, read, requests, templates, {
          now: () => now().toISOString(),
          actor,
          saves: batchSaves
        });
        const added = result.outcomes.filter(item => item.added).length;
        setReturnedOutcomes(result.outcomes);
        // A file that was not added shows as an error, so a batch where nothing worked does not read as a success.
        if (added) setMessage(`Added ${added} of ${files.length} signed cop${files.length === 1 ? 'y' : 'ies'}.`);
        if (added < files.length) setError(`${files.length - added} not added; see Each file below.`);
      } catch (caught) {
        setError(failure(caught, 'The signed copies could not be added.'));
      } finally {
        setBusy(false);
      }
    })();
  };
  const markSaved = useMarkSaved(),
    [showEnded, setShowEnded] = useState(false),
    [draft, setDraft] = useState<NewSaarRequest>(),
    [privilegedText, setPrivilegedText] = useState(''),
    [cancelling, setCancelling] = useState<{id: string; reason: string}>(),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [message, setMessage] = useState('');
  const active = useMemo(
    () =>
      users
        .filter(user => user.systemId === system.id && !user.disabled)
        .sort((left, right) => `${left.last}, ${left.first}`.localeCompare(`${right.last}, ${right.first}`)),
    [users, system.id]
  );
  const organizations = useMemo(
    () =>
      [
        ...new Set(
          [
            ...users.filter(user => user.systemId === system.id).map(user => user.organization),
            ...(system.organizationContacts ?? []).map(contact => contact.organization)
          ].filter(Boolean)
        )
      ].sort((left, right) => left.localeCompare(right)),
    [users, system]
  );
  const shown = requests
    .filter(request => showEnded || request.status === 'open')
    .sort(
      (left, right) =>
        Number(left.status !== 'open') - Number(right.status !== 'open') ||
        Date.parse(left.stageSince) - Date.parse(right.stageSince)
    );
  // Why the SAAR file buttons are off: the form is still being read, or it is missing or could not be read.
  const formNote = formProblem || 'Reading the DD 2875 form…';
  const today = now(),
    stageLabel = (stage: keyof typeof saarStageLabels) =>
      stage === 'accountCreated' ? 'Waiting on account creation' : `Waiting on ${saarStageLabels[stage]} signature`,
    // Before any account creation email, the request waits on the operator, not on the account creator.
    waitingOn = (request: SaarRequest) =>
      request.status === 'open' &&
      request.stage === 'accountCreated' &&
      !firstSaarDraftForStage(request, 'accountCreated')
        ? request.delegatedTo
          ? `Ready to send to ${request.delegatedTo.organization} for account creation`
          : 'Ready for account creation'
        : saarRequestWaitingOn(request, stageLabel),
    // Follow Up only once something was emailed for the stage: a request nobody has emailed needs its first email.
    followUpShown = (request: SaarRequest) => saarFollowUpDue(request, today) && !!lastSaarDraftForStage(request),
    queue = saarQueueSummary(requests, today, stageLabel, {waitingOn, followUpDue: followUpShown});
  const candidate = draft && {
      ...draft,
      privilegedTypes:
        draft.accountType === 'Privileged'
          ? privilegedText
              .split(',')
              .map(value => value.trim())
              .filter(Boolean)
          : []
    },
    problems = candidate ? newSaarRequestProblems(candidate) : [];
  // Opening the start form puts the keyboard in its first field; closing it hands the keyboard back to the button
  // that opened it, so focus never drops to the page behind the window.
  const startForm = useRef<HTMLFormElement>(null),
    startButton = useRef<HTMLButtonElement>(null),
    draftOpen = !!draft,
    draftWasOpen = useRef(false),
    cancelRow = useRef<HTMLSpanElement>(null),
    batchForm = useRef<HTMLFormElement>(null);
  useEffect(() => {
    if (draftOpen) {
      const first = startForm.current?.querySelector<HTMLElement>('select, input, textarea');
      first?.focus();
      startForm.current?.scrollIntoView?.({block: 'nearest'});
    } else if (draftWasOpen.current) startButton.current?.focus();
    draftWasOpen.current = draftOpen;
  }, [draftOpen]);
  const setPerson = (change: Partial<NewSaarRequest['person']>) =>
    setDraft(current => current && {...current, person: {...current.person, ...change}});
  const chooseUser = (id: string) => {
    const user = active.find(item => item.id === id);
    setDraft(
      current =>
        current &&
        (user
          ? {
              ...current,
              userId: user.id,
              person: {
                ...current.person,
                last: user.last,
                first: user.first,
                middle: user.middle,
                organization: user.organization,
                email: user.email
              }
            }
          : {...current, userId: undefined})
    );
  };
  const linkIngested = async (announceNothing: boolean) => {
    if (!send || !readEvidence || !templates || !canWrite) return;
    if (!ingestedSaarCandidates(requests, users, system.id).length) {
      if (announceNothing) setMessage('No new filed SAARs match an open request.');
      return;
    }
    setBusy(true);
    clearResult();
    try {
      const result = await linkIngestedSaars({
        send,
        requests,
        users,
        systemId: system.id,
        templates,
        readEvidence,
        now,
        actor,
        saves: batchSaves
      });
      setMessage(result.linked.join(' ') || (announceNothing ? 'No new filed SAARs match an open request.' : ''));
      if (result.skipped.length) setError(`Some filed SAARs were not linked: ${result.skipped.join(' ')}`);
    } catch (caught) {
      setError(failure(caught, 'Filed SAARs could not be linked.'));
    } finally {
      setBusy(false);
    }
  };
  const pickReceived = (file: File | undefined) => {
    if (receivedInput.current) receivedInput.current.value = '';
    if (!file || !templates) return;
    void (async () => {
      setBusy(true);
      clearResult();
      try {
        const read = await readReceivedSaar(new Uint8Array(await file.arrayBuffer()), templates, {
          users,
          systemId: system.id,
          organizations
        });
        setReceived({...read, filename: file.name.slice(0, 200)});
        setPrivilegedText('');
        setDraft({
          ...(read.userId ? {userId: read.userId} : {}),
          person: read.person,
          accountType: 'General',
          privilegedTypes: [],
          justification: 'As stated in Block 13 of the received SAAR.'
        });
      } catch (caught) {
        setError(failure(caught, 'The received SAAR could not be read.'));
      } finally {
        setBusy(false);
      }
    })();
  };
  const [receivedBatch, setReceivedBatch] = useState<ReceivedSaarRow[]>(),
    [receivedOutcomes, setReceivedOutcomes] = useState<ReceivedSaarOutcome[]>();
  // Each action replaces the window's result: its message, its error and the per-file list under them.
  const clearResult = () => {
    setError('');
    setMessage('');
    setReceivedOutcomes(undefined);
    setReturnedOutcomes(undefined);
  };
  const windowMessage = useMemo<DialogMessageState>(() => ({text: message, tone: 'ok'}), [message]),
    windowError = useMemo<DialogMessageState>(() => ({text: error, tone: 'error'}), [error]),
    eachFile = [
      ...(receivedOutcomes ?? []).map(item => ({
        file: item.file,
        result: item.started ? 'Started' : 'Not started',
        message: item.message
      })),
      ...(returnedOutcomes ?? []).map(item => ({
        file: item.file,
        result: item.added ? 'Added' : 'Not added',
        message: item.message
      }))
    ];
  const pickReceivedFiles = (list: FileList | null) => {
    const files = [...(list ?? [])];
    if (files.length < 2) {
      pickReceived(files[0]);
      return;
    }
    if (receivedInput.current) receivedInput.current.value = '';
    if (!templates) return;
    void (async () => {
      setBusy(true);
      clearResult();
      try {
        if (files.length > maxReceivedSaarBatch)
          throw new Error(`Choose up to ${maxReceivedSaarBatch} SAARs at a time.`);
        const read = await Promise.all(
          files.map(async file => ({name: file.name, bytes: new Uint8Array(await file.arrayBuffer())}))
        );
        setReceivedBatch(
          await readReceivedSaarBatch(read, templates, {users, systemId: system.id, organizations, requests})
        );
      } catch (caught) {
        setError(failure(caught, 'The received SAARs could not be read.'));
      } finally {
        setBusy(false);
      }
    })();
  };
  const startBatch = (rows: ReceivedSaarRow[]) => {
    if (!send || !templates) return;
    void (async () => {
      setBusy(true);
      clearResult();
      try {
        const result = await startReceivedSaarBatch(send, rows, requests, {
          newId,
          now: () => now().toISOString(),
          actor,
          saves: batchSaves
        });
        const started = result.outcomes.filter(item => item.started).length;
        setReceivedOutcomes(result.outcomes);
        markSaved(batchForm.current);
        setReceivedBatch(undefined);
        if (started)
          setMessage(
            `Started ${started} of ${result.outcomes.length} SAAR request${result.outcomes.length === 1 ? '' : 's'}.`
          );
        if (started < result.outcomes.length)
          setError(`${result.outcomes.length - started} not started; see Each file below.`);
      } catch (caught) {
        setError(failure(caught, 'The SAAR requests could not be started.'));
      } finally {
        setBusy(false);
      }
    })();
  };
  // The start form is done once it is started or cancelled, so its fields no longer count as unsaved entries.
  const closeDraft = () => {
    markSaved(startForm.current);
    setDraft(undefined);
    setReceived(undefined);
    setPrivilegedText('');
  };
  const linkedOnOpen = useRef(false);
  const save = async (next: SaarRequest[], audit: string, done: string) => {
    setBusy(true);
    clearResult();
    try {
      await onSave(next, audit);
      setMessage(done);
      return true;
    } catch (caught) {
      setError(failure(caught, 'The SAAR requests could not be saved.'));
      return false;
    } finally {
      setBusy(false);
    }
  };
  const start = async () => {
    if (!candidate) return;
    if (received) {
      if (!send || !templates) return;
      setBusy(true);
      clearResult();
      try {
        const result = await startFromReceivedSaar(send, candidate, received, requests, {
          id: newId(),
          now: today.toISOString(),
          actor,
          filename: received.filename
        });
        await onSave([...requests, result.request], result.audit);
        setMessage(result.message);
        closeDraft();
      } catch (caught) {
        setError(failure(caught, 'The SAAR request could not be started.'));
      } finally {
        setBusy(false);
      }
      return;
    }
    let request: SaarRequest;
    try {
      request = createSaarRequest(candidate, {id: newId(), now: today.toISOString(), actor});
    } catch (caught) {
      setError(failure(caught, 'The SAAR request is incomplete.'));
      return;
    }
    const access =
        request.accountType === 'Privileged' ? `Privileged (${request.privilegedTypes.join(', ')})` : 'General',
      creator = request.delegatedTo
        ? `delegated to ${request.delegatedTo.organization} (${request.delegatedTo.email})`
        : 'created by the system owner';
    if (
      await save(
        [...requests, request],
        `SAAR REQUEST STARTED: ${saarRequestLabel(request)}; ${request.person.designation}; ${access}; account ${creator}${request.userId ? '' : '; new person'}`,
        `Started the SAAR request for ${saarRequestLabel(request)}. Next: the requester's signature.`
      )
    )
      closeDraft();
  };
  const closeOut = async (request: SaarRequest, onFiling = false) => {
    const evidence = saarCloseOutEvidence(request, users, system.id);
    if (!evidence) {
      clearResult();
      setError('File the completed SAAR on the user record first.');
      return;
    }
    let result: ReturnType<typeof closeSaarRequest>;
    try {
      result = closeSaarRequest(request, evidence, {now: today.toISOString(), actor});
    } catch (caught) {
      clearResult();
      setError(failure(caught, 'The SAAR request could not be closed.'));
      return;
    }
    await save(
      requests.map(item => (item.id === request.id ? result.request : item)),
      onFiling ? `${result.audit}; closed when the completed SAAR was filed` : result.audit,
      result.message
    );
  };
  // One save at a time as the window opens: close the request just filed, otherwise link ingested SAARs, so neither overwrites the other.
  useEffect(() => {
    if (!templates || linkedOnOpen.current) return;
    linkedOnOpen.current = true;
    const filed = closeAfterFiling ? requests.find(item => item.id === closeAfterFiling) : undefined;
    if (closeAfterFiling) onCloseAfterFilingUsed?.();
    if (filed && saarCloseOutEvidence(filed, users, system.id)) void closeOut(filed, true);
    else void linkIngested(false);
  });
  const fileCompleted = async (request: SaarRequest) => {
    const copy = completedSaarCopy(request);
    if (!send || !copy || !onFileCompletedSaar) return;
    setBusy(true);
    clearResult();
    try {
      const bytes = await readSaarCopy(send, request, copy.filename),
        // Off the page thread: the handoff name uses the Part IV Created By date, which may need the form's printed labels.
        fields = await (await import('../pdf-check-client')).readSaarFieldsOffThread(bytes).catch(() => undefined);
      onFileCompletedSaar(
        request.id,
        saarRequestUser(request, users, system.id)?.id,
        new File([bytes as BlobPart], completedSaarHandoffName(request, fields), {type: 'application/pdf'})
      );
    } catch (caught) {
      setError(failure(caught, 'The completed SAAR could not be read.'));
    } finally {
      setBusy(false);
    }
  };
  const cancel = async () => {
    const request = requests.find(item => item.id === cancelling?.id);
    if (!request || !cancelling) return;
    let ended: SaarRequest;
    try {
      ended = cancelSaarRequest(request, {now: today.toISOString(), actor, reason: cancelling.reason});
    } catch (caught) {
      clearResult();
      setError(failure(caught, 'The SAAR request could not be cancelled.'));
      return;
    }
    if (
      await save(
        requests.map(item => (item.id === ended.id ? ended : item)),
        `SAAR REQUEST CANCELLED: ${saarRequestLabel(ended)}; ${ended.endReason}`,
        `Cancelled the SAAR request for ${saarRequestLabel(ended)}.`
      )
    ) {
      markSaved(cancelRow.current);
      setCancelling(undefined);
    }
  };
  return (
    <section className="saar-requests" aria-label="SAAR Requests">
      <h2>SAAR Requests</h2>
      {/* Also the reason the SAAR file buttons are disabled, which their tooltip alone cannot give a keyboard user. */}
      {canWrite && send && !templates && (
        <p className="hint" id="saar-form-problem">
          {formNote}
        </p>
      )}
      {canWrite && send && templateProblems.length > 0 && (
        <p className="hint">
          DD 2875 form problems (fix in System Tools &gt; DD 2875 Form): {templateProblems.join(' ')}
        </p>
      )}
      {/* A result can be a success and a failure at once (some filed SAARs linked, others not), so both can show. */}
      <DialogMessage message={windowMessage} />
      {error && <DialogMessage message={windowError} />}
      {eachFile.length > 0 && (
        <details className="saar-batch-outcomes">
          <summary>Each file ({eachFile.length})</summary>
          <ul className="hint">
            {eachFile.map((item, index) => (
              <li key={`${index}:${item.file}`}>
                {item.result}: <b>{item.file}</b> {item.message}
              </li>
            ))}
          </ul>
        </details>
      )}
      <div className="directory-actions">
        {canWrite && !draft && (
          <button
            ref={startButton}
            type="button"
            className="primary"
            disabled={busy}
            onClick={() => {
              setDraft(blank);
              clearResult();
            }}
          >
            Start SAAR Request…
          </button>
        )}
        {canWrite && send && !draft && (
          <>
            <input
              ref={receivedInput}
              type="file"
              accept="application/pdf,.pdf"
              aria-label="Start from Signed SAARs"
              disabled={busy || !templates}
              multiple
              hidden
              onChange={event => pickReceivedFiles(event.target.files)}
            />
            <button
              type="button"
              disabled={busy || !templates}
              title={
                templates
                  ? 'Choose one or more SAARs that reached you signed; several open a review of all of them'
                  : formNote
              }
              aria-describedby={templates ? undefined : 'saar-form-problem'}
              onClick={() => receivedInput.current?.click()}
            >
              Start from Signed SAARs…
            </button>
          </>
        )}
        {canWrite && send && !draft && (
          <>
            <input
              ref={returnedInput}
              type="file"
              accept="application/pdf,.pdf"
              multiple
              aria-label="Add Signed Copies"
              disabled={busy || !templates}
              hidden
              onChange={event => pickReturned(event.target.files)}
            />
            <button
              type="button"
              disabled={busy || !templates}
              title={
                templates ? 'Choose one or more signed SAARs; each goes to the open request with its email' : formNote
              }
              aria-describedby={templates ? undefined : 'saar-form-problem'}
              onClick={() => returnedInput.current?.click()}
            >
              Add Signed Copies…
            </button>
          </>
        )}
        {canWrite && send && readEvidence && (
          <button
            type="button"
            disabled={busy || !templates}
            aria-describedby={templates ? undefined : 'saar-form-problem'}
            onClick={() => void linkIngested(true)}
          >
            Check Filed SAARs
          </button>
        )}
        <label data-ignore-unsaved>
          <input type="checkbox" checked={showEnded} onChange={event => setShowEnded(event.target.checked)} /> Show
          closed and cancelled
        </label>
      </div>
      {canWrite && draft && (
        <form
          ref={startForm}
          className="saar-request-start"
          aria-label="Start SAAR Request"
          onSubmit={event => {
            event.preventDefault();
            void start();
          }}
        >
          <h3>{received ? 'Start from Signed SAAR' : 'Start SAAR Request'}</h3>
          {received && (
            <p className="hint">
              {received.filename}: signed{' '}
              {received.signedStages.map(stage => saarStageLabels[stage]).join(', ') || 'nothing mapped'}.{' '}
              {received.next === 'complete'
                ? 'Every mapped signature is present.'
                : `Next: ${saarStageLabels[received.next]}.`}{' '}
              Check the fields RAPTOR read, choose the account type, then start.
              {received.formOrganization
                ? ` The form says "${received.formOrganization}"; choose the matching Organization.`
                : ''}
            </p>
          )}
          <div className="form-grid">
            <label>
              <span>User Record</span>
              <select
                aria-label="User Record"
                value={draft.userId ?? ''}
                onChange={event => chooseUser(event.target.value)}
              >
                <option value="">New person (no user record)</option>
                {active.map(user => {
                  const label = `${user.last}, ${user.first} (${user.organization})`,
                    twin = active.some(
                      other =>
                        other.id !== user.id &&
                        `${other.last}, ${other.first} (${other.organization})`.toLowerCase() === label.toLowerCase()
                    );
                  return (
                    <option key={user.id} value={user.id}>
                      {twin && user.email ? `${label} · ${user.email}` : label}
                    </option>
                  );
                })}
              </select>
            </label>
            <label>
              <span>
                Last Name<span className="required-marker">(required)</span>
              </span>
              <input
                aria-required="true"
                value={draft.person.last}
                maxLength={100}
                onChange={event => setPerson({last: event.target.value})}
              />
            </label>
            <label>
              <span>
                First Name<span className="required-marker">(required)</span>
              </span>
              <input
                aria-required="true"
                value={draft.person.first}
                maxLength={100}
                onChange={event => setPerson({first: event.target.value})}
              />
            </label>
            <label>
              <span>Middle</span>
              <input
                value={draft.person.middle}
                maxLength={10}
                onChange={event => setPerson({middle: event.target.value})}
              />
            </label>
            <label>
              <span>
                Organization<span className="required-marker">(required)</span>
              </span>
              <select
                aria-label="Organization"
                aria-required="true"
                value={draft.person.organization}
                onChange={event => setPerson({organization: event.target.value})}
              >
                <option value="">Choose…</option>
                {organizations.map(organization => (
                  <option key={organization} value={organization}>
                    {organization}
                  </option>
                ))}
              </select>
            </label>
            <label>
              <span>
                Official Email<span className="required-marker">(required)</span>
              </span>
              <input
                aria-required="true"
                type="email"
                value={draft.person.email}
                maxLength={254}
                readOnly={!!received}
                onChange={event => setPerson({email: event.target.value})}
              />
            </label>
            <label>
              <span>
                MIL / CIV / CTR<span className="required-marker">(required)</span>
              </span>
              <select
                aria-label="MIL / CIV / CTR"
                aria-required="true"
                value={draft.person.designation}
                onChange={event => setPerson({designation: event.target.value as SaarDesignationCode})}
              >
                <option value="">Choose…</option>
                {designations.map(value => (
                  <option key={value} value={value}>
                    {value}
                  </option>
                ))}
              </select>
            </label>
            <label>
              <span>Account Type</span>
              <select
                aria-label="Account Type"
                value={draft.accountType}
                onChange={event =>
                  setDraft({...draft, accountType: event.target.value as NewSaarRequest['accountType']})
                }
              >
                <option>General</option>
                <option>Privileged</option>
              </select>
            </label>
            {draft.accountType === 'Privileged' && (
              <label>
                <span>
                  Privileged Types<span className="required-marker">(required)</span>
                </span>
                <input
                  aria-label="Privileged Types"
                  aria-required="true"
                  placeholder="Admin, CM"
                  value={privilegedText}
                  maxLength={2000}
                  onChange={event => setPrivilegedText(event.target.value)}
                />
              </label>
            )}
            <label>
              <span>Account Created By</span>
              <select
                aria-label="Account Created By"
                value={draft.delegatedTo ? 'delegated' : 'owner'}
                onChange={event =>
                  setDraft({
                    ...draft,
                    delegatedTo: event.target.value === 'delegated' ? {organization: '', email: ''} : undefined
                  })
                }
              >
                <option value="owner">System owner</option>
                <option value="delegated">Delegated organization</option>
              </select>
            </label>
            {draft.delegatedTo && (
              <label>
                <span>
                  Delegated Organization<span className="required-marker">(required)</span>
                </span>
                <select
                  aria-label="Delegated Organization"
                  aria-required="true"
                  value={draft.delegatedTo.organization}
                  onChange={event =>
                    setDraft({
                      ...draft,
                      delegatedTo: {
                        organization: event.target.value,
                        email:
                          delegationEmailFor(system.organizationContacts ?? [], event.target.value) ||
                          draft.delegatedTo?.email ||
                          ''
                      }
                    })
                  }
                >
                  <option value="">Choose…</option>
                  {organizations.map(organization => (
                    <option key={organization} value={organization}>
                      {organization}
                    </option>
                  ))}
                </select>
              </label>
            )}
            {draft.delegatedTo && (
              <label>
                <span>
                  Account Creator Email<span className="required-marker">(required)</span>
                </span>
                <input
                  aria-label="Account Creator Email"
                  aria-required="true"
                  type="email"
                  value={draft.delegatedTo.email}
                  maxLength={254}
                  onChange={event =>
                    setDraft({
                      ...draft,
                      delegatedTo: {organization: draft.delegatedTo?.organization ?? '', email: event.target.value}
                    })
                  }
                />
              </label>
            )}
            {draft.delegatedTo && (
              <OrganizationRecipientPicker
                contacts={system.organizationContacts ?? []}
                noticePolicies={system.organizationNoticePolicies ?? []}
                organization={draft.delegatedTo.organization}
                purpose="the Account Creator Email"
                onPick={email =>
                  setDraft({...draft, delegatedTo: {organization: draft.delegatedTo?.organization ?? '', email}})
                }
              />
            )}
          </div>
          <label className="wide">
            <span>
              Justification for Access<span className="required-marker">(required)</span>
            </span>
            <textarea
              aria-label="Justification for Access"
              aria-required="true"
              value={draft.justification}
              maxLength={2000}
              rows={3}
              onChange={event => setDraft({...draft, justification: event.target.value})}
            />
          </label>
          {problems.length > 0 && (
            <div className="hint saar-still-needed">
              <span id="saar-still-needed">Still needed:</span>
              <ul aria-labelledby="saar-still-needed">
                {problems.map(problem => (
                  <li key={problem}>{problem}</li>
                ))}
              </ul>
            </div>
          )}
          <div className="form-actions">
            <button type="button" disabled={busy} onClick={closeDraft}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={busy || problems.length > 0}>
              {busy ? 'Saving…' : 'Start Request'}
            </button>
          </div>
        </form>
      )}
      {canWrite && receivedBatch && (
        <SaarBatchIntake
          key={receivedBatch.map(row => row.file).join('|')}
          rows={receivedBatch}
          organizations={organizations}
          contacts={system.organizationContacts ?? []}
          noticePolicies={system.organizationNoticePolicies ?? []}
          busy={busy}
          onStart={startBatch}
          onCancel={() => {
            markSaved(batchForm.current);
            setReceivedBatch(undefined);
          }}
          formRef={batchForm}
        />
      )}
      {canWrite && send && templates && !receivedBatch && (
        <SaarAccountCreationDrafts
          requests={requests}
          send={send}
          templates={templates}
          contacts={system.organizationContacts ?? []}
          noticePolicies={system.organizationNoticePolicies ?? []}
          systemName={system.name}
          systemOrganization={system.organization}
          actor={actor}
          now={now}
          onSave={onSave}
        />
      )}
      {queue.length > 0 && (
        <ul className="saar-queue" aria-label="SAAR requests by who they wait on">
          {queue.map(line => (
            <li key={line.waitingOn}>
              {line.waitingOn}: {line.count} (oldest {line.oldestDays} day{line.oldestDays === 1 ? '' : 's'})
              {line.followUps > 0 && <strong> · {line.followUps} due a follow-up</strong>}
            </li>
          ))}
        </ul>
      )}
      {!shown.length ? (
        <div className="empty">{requests.length ? 'No open SAAR requests.' : 'No SAAR requests yet.'}</div>
      ) : (
        <table className="saar-request-table">
          <thead>
            <tr>
              <th scope="col">Person</th>
              <th scope="col">Access</th>
              <th scope="col">Status</th>
              <th scope="col">Days at Stage</th>
              <th scope="col">Started</th>
              {canWrite && (
                <th scope="col">
                  <span className="visually-hidden">Actions</span>
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {shown.map(request => (
              <Fragment key={request.id}>
                <tr>
                  <th scope="row">
                    {saarRequestLabel(request)}
                    <br />
                    <small>
                      {request.person.email} · {request.person.designation}
                      {request.userId ? '' : ' · new person'}
                    </small>
                  </th>
                  <td>
                    {request.accountType}
                    {request.privilegedTypes.length ? ` (${request.privilegedTypes.join(', ')})` : ''}
                    {request.delegatedTo && (
                      <>
                        <br />
                        <small>Account by {request.delegatedTo.organization}</small>
                      </>
                    )}
                  </td>
                  <td>
                    {waitingOn(request)}
                    {request.endReason && (
                      <>
                        <br />
                        <small>{request.endReason}</small>
                      </>
                    )}
                  </td>
                  <td>
                    {request.status === 'open' ? daysAtSaarStage(request, today) : '—'}
                    {followUpShown(request) && (
                      <>
                        <br />
                        <small
                          className="saar-follow-up"
                          title={`No reply for ${saarFollowUpDays} days or more since the last email for this stage`}
                        >
                          Follow Up
                        </small>
                      </>
                    )}
                  </td>
                  <td>
                    {new Date(request.created).toLocaleDateString()}
                    <br />
                    <small>{request.createdBy}</small>
                  </td>
                  {canWrite && (
                    <td>
                      {request.status === 'open' &&
                        request.stage === 'complete' &&
                        (saarCloseOutEvidence(request, users, system.id) ? (
                          <button
                            type="button"
                            className="primary"
                            disabled={busy}
                            onClick={() => void closeOut(request)}
                          >
                            Close Out
                          </button>
                        ) : (
                          send &&
                          onFileCompletedSaar &&
                          completedSaarCopy(request) && (
                            <button
                              type="button"
                              className="primary"
                              disabled={busy}
                              title={
                                saarRequestUser(request, users, system.id)
                                  ? 'Opens the user with the completed SAAR ready to file'
                                  : 'Opens Add User with the completed SAAR'
                              }
                              onClick={() => void fileCompleted(request)}
                            >
                              {saarRequestUser(request, users, system.id)
                                ? 'File on User Record…'
                                : 'Add User and File SAAR…'}
                            </button>
                          )
                        ))}
                      {request.status === 'open' &&
                        (cancelling?.id === request.id ? (
                          <span className="directory-actions" ref={cancelRow}>
                            <span className="hint" id="saar-cancel-effect">
                              Cancelling ends the request; it cannot be reopened. Its in-progress copies are removed
                              later from <code>System\SAAR In Progress</code>.
                            </span>
                            <input
                              aria-label={`Reason for cancelling ${saarRequestLabel(request)}`}
                              aria-describedby="saar-cancel-effect"
                              placeholder="Reason"
                              value={cancelling.reason}
                              maxLength={500}
                              onChange={event => setCancelling({id: request.id, reason: event.target.value})}
                            />
                            <button
                              type="button"
                              disabled={busy}
                              onClick={() => {
                                markSaved(cancelRow.current);
                                setCancelling(undefined);
                              }}
                            >
                              Keep Request
                            </button>
                            <button
                              type="button"
                              disabled={busy || !cancelling.reason.trim()}
                              onClick={() => void cancel()}
                            >
                              Cancel Request
                            </button>
                          </span>
                        ) : (
                          <button
                            type="button"
                            disabled={busy}
                            onClick={() => {
                              markSaved(cancelRow.current);
                              setCancelling({id: request.id, reason: ''});
                            }}
                          >
                            Cancel Request…
                          </button>
                        ))}
                    </td>
                  )}
                </tr>
                {canWrite && send && request.status === 'open' && (
                  <tr className="saar-request-route">
                    <td colSpan={6}>
                      <SaarRequestActions
                        request={request}
                        send={send}
                        templates={templates}
                        contacts={system.organizationContacts ?? []}
                        noticePolicies={system.organizationNoticePolicies ?? []}
                        systemName={system.name}
                        systemOrganization={system.organization}
                        actor={actor}
                        now={now}
                        onChange={(next, audit) =>
                          onSave(
                            requests.map(item => (item.id === next.id ? next : item)),
                            audit
                          )
                        }
                      />
                    </td>
                  </tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}
