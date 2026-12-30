'use client';

import {useEffect, useMemo, useRef, useState} from 'react';
import {readSaarTemplates, type SaarFormRequest} from '../application/saar-form-setup';
import {rememberSaarTemplateNames} from '../application/saar-template-names';
import {ingestedSaarCandidates, linkIngestedSaars, saarRequestUser} from '../application/saar-ingest-link';
import {adoptOfferText, readReceivedSaar, startFromReceivedSaar, type ReceivedSaar} from '../application/saar-received';
import {
  cancelSaarRequestUser,
  linkStartedSaarRequest,
  saarCancelUser,
  saarRequestAdoption,
  saarStartIdentity,
  type SaarCancelChoice,
  type SaarStartIdentity,
  type SaarUserPatch
} from '../application/saar-in-progress-lifecycle';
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
import {saarPersonName, SaarRequestPanel} from './SaarRequestPanel';
import {SaarStatusTable} from './SaarStatusTable';
import {useSaarAccountCreation} from './useSaarAccountCreation';
import {saarNextStep} from '../application/saar-next-step';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';
import {isInProgressUser} from '../domain/user-account-status';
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
import {requestConfirmation} from './ConfirmationCenter';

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
   * audit line goes into deferred, for onAuditBatch to write with the rest of a batch. A user change (an In Progress
   * record created, made Active, disabled or removed) is saved in the same write, applied to the latest records.
   */
  onSave: (requests: SaarRequest[], audit: string, deferred?: string[], patch?: SaarUserPatch) => Promise<void>;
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
 * works in two panes: selecting a person opens that request beside the list, with its one next step; with nothing
 * selected the pane shows who each request waits on, the account creation drafts and Check Filed SAARs. Starting a
 * request or reviewing several signed SAARs takes the window's place until it is done. Read-Only Access sees a status
 * table only (SaarStatusTable).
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
  // Batches save each row locally. With the launcher each row's audit line is kept there too; in browser mode the lines
  // are written in chunks of ten. The copies of ended requests are
  // removed by the launcher after a Session Commit publishes the record, never from here.
  const batchSaves: SaarBatchSaves = {save: onSave, auditBatch: onAuditBatch, chunk: send ? 1 : undefined};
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
    // The Active record with no Official Email the operator was offered; the next Start links it.
    [adoptOffer, setAdoptOffer] = useState<string>(),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [message, setMessage] = useState('');
  // The User Record picker: In Progress users are left out, because they already have the open request.
  const active = useMemo(
    () =>
      users
        .filter(user => user.systemId === system.id && !user.disabled && !isInProgressUser(user))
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
    // Read-Only Access sees this text as its Status column, so it holds status only; the delegated Organization counts
    // as status. tests/saar-window-read-only.test.ts pins that no contact, end or creator details reach it.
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
  // The offer stands only while the draft still names that record: an edit that makes it a new person drops the label.
  const offerStands = (() => {
    if (!adoptOffer || !candidate) return false;
    try {
      const identity = saarStartIdentity(candidate, users, system.id);
      return identity.kind === 'adopt' && identity.user.id === adoptOffer;
    } catch {
      return false;
    }
  })();
  const startForm = useRef<HTMLFormElement>(null),
    startButton = useRef<HTMLButtonElement>(null),
    receivedButton = useRef<HTMLButtonElement>(null),
    batchForm = useRef<HTMLFormElement>(null);
  // Opening the start form or the batch review puts the keyboard in its first field. Closing it goes to the request
  // it started, or back to the button that opened it, which reappears with the list.
  const [receivedBatch, setReceivedBatch] = useState<ReceivedSaarRow[]>(),
    formOpen = !!draft || !!receivedBatch,
    formWasOpen = useRef(false),
    opener = useRef<'start' | 'received'>('start');
  const [selectedId, setSelectedId] = useState<string>(),
    panelHeading = useRef<HTMLHeadingElement>(null),
    overviewHeading = useRef<HTMLHeadingElement>(null),
    panelArea = useRef<HTMLDivElement>(null),
    listArea = useRef<HTMLDivElement>(null),
    focusAfterRender = useRef<(() => HTMLElement | null | undefined) | undefined>(undefined);
  useEffect(() => {
    if (formOpen) {
      const form = startForm.current ?? batchForm.current;
      form?.querySelector<HTMLElement>('select, input, textarea')?.focus();
      form?.scrollIntoView?.({block: 'nearest'});
    } else if (formWasOpen.current)
      (panelHeading.current ?? (opener.current === 'received' ? receivedButton.current : startButton.current))?.focus();
    formWasOpen.current = formOpen;
  }, [formOpen]);
  // Selecting a request, going back, or a request leaving the list says where the keyboard goes once the panel is drawn.
  useEffect(() => {
    const target = focusAfterRender.current;
    if (!target) return;
    focusAfterRender.current = undefined;
    target()?.focus();
  });
  // Full Access works in two panes: the list, and the selected request or the overview beside it.
  const panes = canWrite && !!send,
    selected = panes ? requests.find(item => item.id === selectedId) : undefined;
  // The panel's fields go when another request or the overview takes its place, so they no longer count as unsaved.
  const showRequest = (id: string | undefined, focus: () => HTMLElement | null | undefined) => {
    markSaved(panelArea.current?.querySelector('.saar-request-panel'));
    setSelectedId(id);
    focusAfterRender.current = focus;
  };
  // A start form or batch review replaces the panes; when it closes, the keyboard goes to what it started or opened it.
  const clearSelection = () => {
    markSaved(panelArea.current?.querySelector('.saar-request-panel'));
    setSelectedId(undefined);
  };
  // Choosing the request already shown only moves the keyboard: its typed fields stay unsaved, and no render is due
  // to run a pending focus later, in the middle of typing.
  const select = (id: string) => {
    if (id === selectedId) {
      panelHeading.current?.focus();
      return;
    }
    showRequest(id, () => panelHeading.current);
  };
  const back = () => {
    const id = selectedId;
    showRequest(
      undefined,
      () =>
        [...(listArea.current?.querySelectorAll<HTMLButtonElement>('button[data-request-id]') ?? [])].find(
          button => button.dataset.requestId === id
        ) ?? overviewHeading.current
    );
  };
  // A request that closed or was cancelled stays in view only while closed and cancelled requests are shown.
  const leaveRequest = (id: string) => {
    if (selectedId !== id) return;
    if (showEnded) showRequest(id, () => panelHeading.current);
    else showRequest(undefined, () => overviewHeading.current);
  };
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
        clearSelection();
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
  const [receivedOutcomes, setReceivedOutcomes] = useState<ReceivedSaarOutcome[]>();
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
        clearSelection();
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
          users,
          systemId: system.id,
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
    setAdoptOffer(undefined);
    setReceived(undefined);
    setPrivilegedText('');
  };
  const linkedOnOpen = useRef(false);
  const save = async (next: SaarRequest[], audit: string, done: string, patch?: SaarUserPatch) => {
    setBusy(true);
    clearResult();
    try {
      await onSave(next, audit, undefined, patch);
      setMessage(done);
      return true;
    } catch (caught) {
      setError(failure(caught, 'The SAAR requests could not be saved.'));
      return false;
    } finally {
      setBusy(false);
    }
  };
  // The identity check runs before anything is stored. An Active record with no Official Email and the same name and
  // organization is offered once: the next Start uses it.
  const startIdentity = (): SaarStartIdentity | undefined => {
    if (!candidate) return;
    try {
      const identity = saarStartIdentity(candidate, users, system.id);
      if (identity.kind === 'adopt' && adoptOffer !== identity.user.id) {
        setAdoptOffer(identity.user.id);
        setError(adoptOfferText(identity.user));
        return;
      }
      return identity;
    } catch (caught) {
      setError(failure(caught, 'The SAAR request could not be started.'));
      return;
    }
  };
  const start = async () => {
    if (!candidate) return;
    setError('');
    const identity = startIdentity();
    if (!identity) return;
    if (received) {
      if (!send || !templates) return;
      setBusy(true);
      clearResult();
      try {
        const result = await startFromReceivedSaar(send, candidate, received, requests, {
          id: newId(),
          now: today.toISOString(),
          actor,
          filename: received.filename,
          users,
          systemId: system.id,
          userId: newId(),
          adopt: identity.kind === 'adopt'
        });
        await onSave([...requests, result.request], result.audit, undefined, result.patch);
        setMessage(result.message);
        closeDraft();
        setSelectedId(result.request.id);
      } catch (caught) {
        setError(failure(caught, 'The SAAR request could not be started.'));
      } finally {
        setBusy(false);
      }
      return;
    }
    let request: SaarRequest, linked: ReturnType<typeof linkStartedSaarRequest>;
    try {
      linked = linkStartedSaarRequest(
        createSaarRequest(candidate, {id: newId(), now: today.toISOString(), actor}),
        identity,
        users,
        system.id,
        {userId: newId(), now: today.toISOString(), actor}
      );
      request = linked.request;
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
        `SAAR REQUEST STARTED: ${saarRequestLabel(request)}; ${request.person.designation}; ${access}; account ${creator}${linked.audit}`,
        `Started the SAAR request for ${saarRequestLabel(request)}. Next: the requester's signature.${linked.message}`,
        linked.patch
      )
    ) {
      closeDraft();
      setSelectedId(request.id);
    }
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
    if (
      await save(
        requests.map(item => (item.id === request.id ? result.request : item)),
        onFiling ? `${result.audit}; closed when the completed SAAR was filed` : result.audit,
        result.message,
        result.patch
      )
    )
      leaveRequest(request.id);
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
  const cancel = async (request: SaarRequest, reason: string, choice: SaarCancelChoice) => {
    let ended: SaarRequest;
    try {
      ended = cancelSaarRequest(request, {now: today.toISOString(), actor, reason});
    } catch (caught) {
      clearResult();
      setError(failure(caught, 'The SAAR request could not be cancelled.'));
      return false;
    }
    // An In Progress user never outlives its request: a record that existed before returns to Active; one the request
    // created is removed, kept as Disabled, deleted, or given a new request.
    const target = saarCancelUser(request, users, system.id);
    // Deleting a record is confirmed the way Delete User confirms it.
    if (
      target &&
      !target.adopted &&
      target.documents &&
      choice === 'delete' &&
      !(await requestConfirmation({
        title: `Delete ${target.user.last}, ${target.user.first}?`,
        summary:
          'The SAAR request is cancelled and the User Directory record is removed now. Its documents move to the organization Archive at the next Commit. Reversal requires restoration from a verified backup.',
        items: [
          `Organization: ${target.user.organization}`,
          `Roles: ${target.user.roles.join(', ') || 'None'}`,
          `Associated documents: ${target.documents}`,
          `Justification: SAAR request cancelled: ${ended.endReason ?? ''}`,
          'SAARs are kept permanently; other located documents move to the organization Archive.'
        ],
        confirmLabel: 'Delete User',
        danger: true
      }))
    )
      return false;
    const withUser = target
      ? cancelSaarRequestUser(requests, ended, target, choice, {
          now: today.toISOString(),
          actor,
          newRequestId: newId()
        })
      : undefined;
    const saved = await save(
      withUser?.requests ?? requests.map(item => (item.id === ended.id ? ended : item)),
      `SAAR REQUEST CANCELLED: ${saarRequestLabel(ended)}; ${ended.endReason}${withUser?.audit ?? ''}`,
      `Cancelled the SAAR request for ${saarRequestLabel(ended)}.${withUser?.message ?? ''}`,
      withUser?.patch
    );
    if (saved) leaveRequest(request.id);
    return saved;
  };
  // The one-time link for an open request started before In Progress users existed.
  const adopt = async (request: SaarRequest, identity: SaarStartIdentity) => {
    let linked: ReturnType<typeof linkStartedSaarRequest>;
    try {
      linked = linkStartedSaarRequest(request, identity, users, system.id, {
        userId: newId(),
        now: today.toISOString(),
        actor
      });
    } catch (caught) {
      clearResult();
      setError(failure(caught, 'No user record could be linked.'));
      return;
    }
    await save(
      requests.map(item => (item.id === request.id ? linked.request : item)),
      `SAAR REQUEST IN PROGRESS USER: ${saarRequestLabel(request)}${linked.audit.replace('; new person', '')} for the open request`,
      `Linked the SAAR request for ${saarRequestLabel(request)} to a user record.${linked.message}`,
      linked.patch
    );
  };
  const accountCreation = useSaarAccountCreation({
    requests,
    send,
    templates,
    contacts: system.organizationContacts ?? [],
    systemName: system.name,
    systemOrganization: system.organization,
    actor,
    now,
    onSave
  });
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
      {/* A start form or a batch review takes the window's place while it is open, so its Cancel is the only Cancel. */}
      {!formOpen && (
        <div className="directory-actions">
          {canWrite && (
            <button
              ref={startButton}
              type="button"
              disabled={busy}
              onClick={() => {
                opener.current = 'start';
                clearSelection();
                setDraft(blank);
                clearResult();
              }}
            >
              Start SAAR Request…
            </button>
          )}
          {canWrite && send && (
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
                ref={receivedButton}
                type="button"
                disabled={busy || !templates}
                title={
                  templates
                    ? 'Choose one or more SAARs that reached you signed; several open a review of all of them'
                    : formNote
                }
                aria-describedby={templates ? undefined : 'saar-form-problem'}
                onClick={() => {
                  opener.current = 'received';
                  receivedInput.current?.click();
                }}
              >
                Start from Signed SAARs…
              </button>
            </>
          )}
          {canWrite && send && (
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
          <label data-ignore-unsaved>
            <input
              type="checkbox"
              checked={showEnded}
              onChange={event => {
                setShowEnded(event.target.checked);
                // A closed or cancelled request leaves the list, so its panel goes too.
                if (!event.target.checked && selected && selected.status !== 'open') setSelectedId(undefined);
              }}
            />{' '}
            Show closed and cancelled
          </label>
        </div>
      )}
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
                <option value="">New person (no user record yet)</option>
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
              {busy ? 'Saving…' : offerStands ? 'Use This Record and Start' : 'Start Request'}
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
      {!canWrite && (
        <SaarStatusTable
          requests={shown}
          total={requests.length}
          queue={queue}
          waitingOn={waitingOn}
          followUpShown={followUpShown}
          today={today}
        />
      )}
      {canWrite && !formOpen && !panes && queue.length > 0 && (
        <ul className="saar-queue" aria-label="SAAR requests by who they wait on">
          {queue.map(line => (
            <li key={line.waitingOn}>
              {line.waitingOn}: {line.count} (oldest {line.oldestDays} day{line.oldestDays === 1 ? '' : 's'})
              {line.followUps > 0 && <strong> · {line.followUps} due a follow-up</strong>}
            </li>
          ))}
        </ul>
      )}
      {canWrite && !formOpen && (
        <div className={panes ? 'saar-panes' : undefined}>
          <div ref={listArea}>
            {!shown.length ? (
              <div className="empty">{requests.length ? 'No open SAAR requests.' : 'No SAAR requests yet.'}</div>
            ) : (
              <table className="saar-request-table">
                <thead>
                  <tr>
                    <th scope="col">Person</th>
                    <th scope="col">{panes ? 'Waiting On' : 'Status'}</th>
                    <th scope="col">Days at Stage</th>
                  </tr>
                </thead>
                <tbody>
                  {shown.map(request => (
                    <tr key={request.id} className={request.id === selected?.id ? 'selected' : undefined}>
                      <th scope="row">
                        {/* Full Access selects a request by its name; outside the portable launcher there is no panel to open. */}
                        {panes ? (
                          <button
                            type="button"
                            className="link-button"
                            data-request-id={request.id}
                            aria-current={request.id === selected?.id ? 'true' : undefined}
                            onClick={() => select(request.id)}
                          >
                            {saarPersonName(request)}
                          </button>
                        ) : (
                          saarPersonName(request)
                        )}
                        <br />
                        <small>
                          {request.person.organization}
                          {panes ? ` · ${request.person.email}` : ''}
                        </small>
                      </th>
                      {/* An ended request waits on nobody: under Waiting On it shows when it ended, as the panel does. */}
                      <td>
                        {waitingOn(request)}
                        {panes && request.status !== 'open' && request.ended
                          ? ` ${new Date(request.ended).toLocaleDateString()}`
                          : ''}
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
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
          </div>
          {panes && send && (
            <div className="saar-panel" ref={panelArea}>
              {selected ? (
                <SaarRequestPanel
                  key={selected.id}
                  request={selected}
                  status={waitingOn(selected)}
                  followUpShown={followUpShown(selected)}
                  daysAtStage={daysAtSaarStage(selected, today)}
                  next={saarNextStep(selected, {
                    filed: !!saarCloseOutEvidence(selected, users, system.id),
                    completedCopy: !!completedSaarCopy(selected),
                    userRecord: !!saarRequestUser(selected, users, system.id),
                    batches: accountCreation.batches,
                    followUps: accountCreation.followUps,
                    now: today
                  })}
                  send={send}
                  templates={templates}
                  contacts={system.organizationContacts ?? []}
                  noticePolicies={system.organizationNoticePolicies ?? []}
                  systemName={system.name}
                  systemOrganization={system.organization}
                  actor={actor}
                  now={now}
                  accountCreation={accountCreation}
                  windowBusy={busy}
                  headingRef={panelHeading}
                  onBack={back}
                  onChange={(next, audit) =>
                    onSave(
                      requests.map(item => (item.id === next.id ? next : item)),
                      audit
                    )
                  }
                  onCloseOut={() => void closeOut(selected)}
                  onFile={onFileCompletedSaar ? () => void fileCompleted(selected) : undefined}
                  adoption={
                    saarRequestUser(selected, users, system.id)
                      ? undefined
                      : saarRequestAdoption(selected, users, system.id)
                  }
                  onAdopt={identity => void adopt(selected, identity)}
                  cancelUser={saarCancelUser(selected, users, system.id)}
                  onCancel={(reason, choice) => cancel(selected, reason, choice)}
                />
              ) : (
                <div className="saar-overview">
                  <h3 ref={overviewHeading} tabIndex={-1}>
                    Waiting On
                  </h3>
                  {queue.length > 0 ? (
                    <ul className="saar-queue" aria-label="SAAR requests by who they wait on">
                      {queue.map(line => (
                        <li key={line.waitingOn}>
                          {line.waitingOn}: {line.count} (oldest {line.oldestDays} day
                          {line.oldestDays === 1 ? '' : 's'})
                          {line.followUps > 0 && <strong> · {line.followUps} due a follow-up</strong>}
                        </li>
                      ))}
                    </ul>
                  ) : (
                    <p className="hint">No open requests.</p>
                  )}
                  {templates && (
                    <SaarAccountCreationDrafts
                      accountCreation={accountCreation}
                      contacts={system.organizationContacts ?? []}
                      noticePolicies={system.organizationNoticePolicies ?? []}
                    />
                  )}
                  {readEvidence && (
                    <div className="saar-panel-section">
                      <button
                        type="button"
                        disabled={busy || !templates}
                        aria-describedby={templates ? undefined : 'saar-form-problem'}
                        onClick={() => void linkIngested(true)}
                      >
                        Check Filed SAARs
                      </button>
                    </div>
                  )}
                  {queue.length === 0 && (
                    <dl className="saar-panel-section hint">
                      <dt>Start from Signed SAARs</dt>
                      <dd>A signed SAAR that arrived with no request in RAPTOR.</dd>
                      <dt>Add Signed Copies</dt>
                      <dd>A copy a signer returned for an open request.</dd>
                    </dl>
                  )}
                </div>
              )}
            </div>
          )}
        </div>
      )}
    </section>
  );
}
