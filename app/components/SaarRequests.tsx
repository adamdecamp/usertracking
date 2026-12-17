'use client';

import {Fragment, useEffect, useMemo, useRef, useState} from 'react';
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
  endedSaarRequestIds,
  removeEndedSaarCopies,
  saarCloseOutEvidence
} from '../application/saar-closeout';
import {readSaarCopy} from '../application/saar-routing';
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
import {isInProgressUser} from '../domain/user-account-status';
import {
  cancelSaarRequest,
  createSaarRequest,
  daysAtSaarStage,
  delegationEmailFor,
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
import {StatusLine} from './StatusLine';
import {useMarkSaved} from './AccessibleModal';
import {requestConfirmation} from './ConfirmationCenter';

const failure = (caught: unknown, fallback: string) => (caught instanceof Error ? caught.message : fallback);
const designations: SaarDesignationCode[] = ['MIL', 'CIV', 'CTR'];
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
   * Saves the system's whole request list and records the audit line. A user change (an In Progress record created,
   * made Active, disabled or removed) is saved in the same write, applied to the latest records.
   */
  onSave: (requests: SaarRequest[], audit: string, patch?: SaarUserPatch) => Promise<void>;
  now?: (() => Date) | undefined;
  newId?: (() => string) | undefined;
  /** Launcher access for routing and returned copies; absent outside the portable launcher. */
  send?: SaarFormRequest | undefined;
  /** Reads a filed evidence file, so SAARs that Sync, Outlook intake or a manual add brought in can be linked. */
  readEvidence?: ((path: string, name: string) => Promise<Uint8Array>) | undefined;
  /** Opens the user's update (or Add User for a new person) with the completed SAAR, so it is filed under the usual evidence rules. */
  onFileCompletedSaar?: ((requestId: string, userId: string | undefined, file: File) => void) | undefined;
  /** The request whose completed SAAR the operator just filed through File Completed SAAR: it is closed as this window opens. */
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
              "Set up this system's DD 2875 form in System Tools > DD 2875 Form to route SAARs and read returned copies."
            ].join(' ')
          );
      },
      caught => {
        if (active)
          setFormProblem(caught instanceof Error ? caught.message : 'The DD 2875 form status could not be read.');
      }
    );
    return () => {
      active = false;
    };
  }, [system.id, canWrite]);
  const requests = useMemo(() => system.saarRequests ?? [], [system.saarRequests]);
  // Copies of requests that are no longer open are removed when the list opens and whenever a request ends.
  const lastRequests = useRef<{system: string; requests: readonly SaarRequest[]}>(undefined);
  useEffect(() => {
    const send = latestSend.current,
      previous = lastRequests.current;
    lastRequests.current = {system: system.id, requests};
    if (!send || !canWrite) return;
    if (previous?.system === system.id && !endedSaarRequestIds(previous.requests, requests).length) return;
    void removeEndedSaarCopies(send);
  }, [system.id, canWrite, requests]);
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
      setError('');
      setMessage('');
      setReturnedOutcomes(undefined);
      try {
        if (files.length > maxReturnedSaarBatch)
          throw new Error(`Choose up to ${maxReturnedSaarBatch} SAARs at a time.`);
        const read = await Promise.all(
          files.map(async file => ({name: file.name, bytes: new Uint8Array(await file.arrayBuffer())}))
        );
        const result = await addReturnedSaars(send, read, requests, templates, {
          now: () => now().toISOString(),
          actor,
          onApplied: (next, audit) => onSave(next, audit)
        });
        const added = result.outcomes.filter(item => item.added).length;
        setReturnedOutcomes(result.outcomes);
        setMessage(`Added ${added} of ${files.length} returned SAAR${files.length === 1 ? '' : 's'}.`);
      } catch (caught) {
        setError(failure(caught, 'The returned SAARs could not be added.'));
      } finally {
        setBusy(false);
      }
    })();
  };
  const markSaved = useMarkSaved(),
    [showEnded, setShowEnded] = useState(false),
    [draft, setDraft] = useState<NewSaarRequest>(),
    [privilegedText, setPrivilegedText] = useState(''),
    [cancelling, setCancelling] = useState<{id: string; reason: string; choice: SaarCancelChoice}>(),
    // The Active record with no Official Email the operator was offered; the next Start links it.
    [adoptOffer, setAdoptOffer] = useState<string>(),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [message, setMessage] = useState('');
  // The Existing User picker: In Progress users are left out, because they already have the open request.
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
  const today = now(),
    queue = saarQueueSummary(requests, today, stage => `Waiting on ${saarStageLabels[stage]}`),
    stageLabel = (stage: keyof typeof saarStageLabels) => `Waiting on ${saarStageLabels[stage]}`;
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
    setError('');
    setMessage('');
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
        save: onSave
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
      setError('');
      setMessage('');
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
      setError('');
      setMessage('');
      setReceivedOutcomes(undefined);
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
      setError('');
      setMessage('');
      try {
        const result = await startReceivedSaarBatch(send, rows, requests, {
          newId,
          now: () => now().toISOString(),
          actor,
          users,
          systemId: system.id,
          onApplied: (next, audit, patch) => onSave(next, audit, patch)
        });
        const started = result.outcomes.filter(item => item.started).length;
        setReceivedOutcomes(result.outcomes);
        markSaved(batchForm.current);
        setReceivedBatch(undefined);
        setMessage(
          `Started ${started} of ${result.outcomes.length} SAAR request${result.outcomes.length === 1 ? '' : 's'}.`
        );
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
    setError('');
    setMessage('');
    try {
      await onSave(next, audit, patch);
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
      setError('');
      setMessage('');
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
        await onSave([...requests, result.request], result.audit, result.patch);
        setMessage(result.message);
        closeDraft();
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
        `The SAAR request for ${saarRequestLabel(request)} is started. It waits on the requester's signature.${linked.message}`,
        linked.patch
      )
    )
      closeDraft();
  };
  const closeOut = async (request: SaarRequest, onFiling = false) => {
    const evidence = saarCloseOutEvidence(request, users, system.id);
    if (!evidence) {
      setError('File the completed SAAR on the user first.');
      return;
    }
    let result: ReturnType<typeof closeSaarRequest>;
    try {
      result = closeSaarRequest(request, evidence, {now: today.toISOString(), actor});
    } catch (caught) {
      setError(failure(caught, 'The SAAR request could not be closed.'));
      return;
    }
    await save(
      requests.map(item => (item.id === request.id ? result.request : item)),
      onFiling ? `${result.audit}; closed when the completed SAAR was filed` : result.audit,
      result.message,
      result.patch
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
    setError('');
    setMessage('');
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
      setError(failure(caught, 'The SAAR request could not be cancelled.'));
      return;
    }
    // An In Progress user never outlives its request: a record that existed before returns to Active; one the request
    // created is removed, kept as Disabled, deleted, or given a new request.
    const target = saarCancelUser(request, users, system.id);
    // Deleting a record is confirmed the way Delete User confirms it.
    if (
      target &&
      !target.adopted &&
      target.documents &&
      cancelling.choice === 'delete' &&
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
      return;
    const withUser = target
      ? cancelSaarRequestUser(requests, ended, target, cancelling.choice, {
          now: today.toISOString(),
          actor,
          newRequestId: newId()
        })
      : undefined;
    if (
      await save(
        withUser?.requests ?? requests.map(item => (item.id === ended.id ? ended : item)),
        `SAAR REQUEST CANCELLED: ${saarRequestLabel(ended)}; ${ended.endReason}${withUser?.audit ?? ''}`,
        `The SAAR request for ${saarRequestLabel(ended)} is cancelled.${withUser?.message ?? ''}`,
        withUser?.patch
      )
    ) {
      markSaved(cancelRow.current);
      setCancelling(undefined);
    }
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
      setError(failure(caught, 'No user record could be linked.'));
      return;
    }
    await save(
      requests.map(item => (item.id === request.id ? linked.request : item)),
      `SAAR REQUEST IN PROGRESS USER: ${saarRequestLabel(request)}${linked.audit.replace('; new person', '')} for the open request`,
      `The SAAR request for ${saarRequestLabel(request)} is linked to a user record.${linked.message}`,
      linked.patch
    );
  };
  return (
    <section className="saar-requests" aria-label="SAAR Requests">
      <p className="eyebrow">User Administration</p>
      <h2>SAAR Requests</h2>
      <p className="hint">
        Each SAAR request shows the signature it waits on and for how long. Signers sign in their own PDF reader; RAPTOR
        never signs. When another organization creates the account, the request waits for that organization to return
        the completed SAAR.
      </p>
      {/* Also the reason the SAAR file buttons are disabled, which their tooltip alone cannot give a keyboard user. */}
      {canWrite && send && formProblem && (
        <p className="hint" id="saar-form-problem">
          {formProblem}
        </p>
      )}
      {canWrite && send && templateProblems.length > 0 && (
        <p className="hint">
          Some DD 2875 templates have a problem (see System Tools &gt; DD 2875 Form): {templateProblems.join(' ')}
        </p>
      )}
      <StatusLine className="hint" message={message} />
      {error && (
        <p className="restore-warning" role="alert">
          {error}
        </p>
      )}
      {receivedOutcomes && (
        <ul className="hint saar-batch-outcomes" aria-label="Received SAARs">
          {receivedOutcomes.map((item, index) => (
            <li key={`${index}:${item.file}`}>
              {item.started ? 'Started' : 'Not started'}: <b>{item.file}</b> {item.message}
            </li>
          ))}
        </ul>
      )}
      {returnedOutcomes && (
        <ul className="hint saar-batch-outcomes" aria-label="Returned SAARs">
          {returnedOutcomes.map((item, index) => (
            <li key={`${index}:${item.file}`}>
              {item.added ? 'Added' : 'Not added'}: <b>{item.file}</b> {item.message}
            </li>
          ))}
        </ul>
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
              setError('');
              setMessage('');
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
              aria-label="Start from Received SAAR"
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
                  : 'Set up the DD 2875 form in System Tools first'
              }
              aria-describedby={!templates && formProblem ? 'saar-form-problem' : undefined}
              onClick={() => receivedInput.current?.click()}
            >
              Start from Received SAAR…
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
              aria-label="Add Returned SAARs"
              disabled={busy || !templates}
              hidden
              onChange={event => pickReturned(event.target.files)}
            />
            <button
              type="button"
              disabled={busy || !templates}
              title={
                templates
                  ? 'Choose one or more signed SAARs; each goes to the open request with its email'
                  : 'Set up the DD 2875 form in System Tools first'
              }
              aria-describedby={!templates && formProblem ? 'saar-form-problem' : undefined}
              onClick={() => returnedInput.current?.click()}
            >
              Add Returned SAARs…
            </button>
          </>
        )}
        {canWrite && send && readEvidence && (
          <button type="button" disabled={busy || !templates} onClick={() => void linkIngested(true)}>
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
          <h3>{received ? 'Start from Received SAAR' : 'Start SAAR Request'}</h3>
          {received && (
            <p className="hint">
              {received.filename}: signed{' '}
              {received.signedStages.map(stage => saarStageLabels[stage]).join(', ') || 'nothing mapped'}.{' '}
              {received.next === 'complete'
                ? 'Every mapped signature is present.'
                : `Next: ${saarStageLabels[received.next]}.`}{' '}
              Check what RAPTOR read from the form, choose the account type, and start the request.
              {received.formOrganization
                ? ` The form names the organization "${received.formOrganization}"; choose the matching organization.`
                : ''}
            </p>
          )}
          <div className="form-grid">
            <label>
              <span>Existing User</span>
              <select
                aria-label="Existing User"
                value={draft.userId ?? ''}
                onChange={event => chooseUser(event.target.value)}
              >
                <option value="">New person</option>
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
                  Return Email<span className="required-marker">(required)</span>
                </span>
                <input
                  aria-label="Return Email"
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
            <ul className="hint">
              {problems.map(problem => (
                <li key={problem}>{problem}</li>
              ))}
            </ul>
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
              <th scope="col">Days</th>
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
                    {canWrite &&
                      !saarRequestUser(request, users, system.id) &&
                      (adoption =>
                        adoption &&
                        ('problem' in adoption ? (
                          <>
                            <br />
                            <small>{adoption.problem}</small>
                          </>
                        ) : (
                          <>
                            <br />
                            <button
                              type="button"
                              disabled={busy}
                              title="Links this request to a user record so documents can be filed while the account is created"
                              onClick={() => void adopt(request, adoption.identity)}
                            >
                              {adoption.label}
                            </button>
                          </>
                        )))(saarRequestAdoption(request, users, system.id))}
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
                    {saarRequestWaitingOn(request, stageLabel)}
                    {request.endReason && (
                      <>
                        <br />
                        <small>{request.endReason}</small>
                      </>
                    )}
                  </td>
                  <td>
                    {request.status === 'open' ? daysAtSaarStage(request, today) : '—'}
                    {saarFollowUpDue(request, today) && (
                      <>
                        <br />
                        <small
                          className="saar-follow-up"
                          title={`No reply for ${saarFollowUpDays} days or more since the last draft for this stage`}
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
                              File Completed SAAR…
                            </button>
                          )
                        ))}
                      {request.status === 'open' &&
                        (cancelling?.id === request.id ? (
                          <span className="directory-actions" ref={cancelRow}>
                            <input
                              aria-label={`Reason for cancelling ${saarRequestLabel(request)}`}
                              placeholder="Reason"
                              value={cancelling.reason}
                              maxLength={500}
                              onChange={event => setCancelling({...cancelling, reason: event.target.value})}
                            />
                            {(target =>
                              target &&
                              (target.adopted ? (
                                <small>The user record existed before this request and returns to Active.</small>
                              ) : target.documents ? (
                                <label>
                                  <small>
                                    The In Progress user record holds {target.documents} document
                                    {target.documents === 1 ? '' : 's'}.
                                  </small>
                                  <select
                                    aria-label={`What happens to ${target.user.last}, ${target.user.first}'s In Progress user record`}
                                    value={cancelling.choice}
                                    onChange={event =>
                                      setCancelling({...cancelling, choice: event.target.value as SaarCancelChoice})
                                    }
                                  >
                                    <option value="disable">Keep as Disabled</option>
                                    <option value="delete">Delete the user record</option>
                                    <option value="restart">Keep it and start a new request</option>
                                  </select>
                                </label>
                              ) : (
                                <small>The In Progress user record holds no documents and is removed.</small>
                              )))(saarCancelUser(request, users, system.id))}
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
                              {(target =>
                                cancelling.choice === 'delete' && target?.documents && !target.adopted
                                  ? 'Cancel Request and Delete User'
                                  : 'Cancel Request')(saarCancelUser(request, users, system.id))}
                            </button>
                          </span>
                        ) : (
                          <button
                            type="button"
                            disabled={busy}
                            onClick={() => {
                              markSaved(cancelRow.current);
                              setCancelling({id: request.id, reason: '', choice: 'disable'});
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
