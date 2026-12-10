'use client';

import {useState} from 'react';
import {notify} from './NotificationCenter';
import {OutlookSendFromSetting} from './OutlookSendFromSetting';
import {AllUsersEmail} from './AllUsersEmail';
import {IndividualOutstandingEmails} from './IndividualOutstandingEmails';
import {detailedErrorMessage, errorDetail} from '../error-utils';
import {artifactKinds} from '../filename-utils';
import {calendarDateLabel} from '../compliance-time-zone';
import {exceptionFor, isDueWithin30Days, requiredKinds, statusFor} from '../user-status-utils';
import {
  availableNotificationKinds,
  notificationBody,
  outlookDraftSubject,
  notificationKindForState,
  notificationTemplateFor,
  qualificationMemoTemplatePattern,
  userAgreementTemplateFilename,
  type NotificationIssue,
  type NotificationState
} from '../notification-utils';
import {notificationRecipientBatches} from '../workflow-utils';
import type {SystemRecord, UserRecord} from '../domain/tracker-models';
import type {StorageRoot} from '../tracker-workflow-types';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders';
import {decodeOperationReceipt} from '../infrastructure/portable-contracts';
import {
  acquireLease,
  appendAudit,
  isPortableRoot,
  leaseHolderMessage,
  portableRequest,
  reportOperationalError,
  rootFor,
  trackerWindow
} from '../storage-session';
import {releaseLease} from '../system-storage';
import {outlookRequest, validEmail} from '../page-helpers';
import {noticePolicyFor} from '../domain/organization-notice-policy';
import type {OrganizationNoticeEntry} from '../application/organization-notice';
import {overdueOrMissingNotices} from '../application/outstanding-requirements';

const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;
/** "3 users · 5 documents" for a notice that covers every overdue or missing document. */
const noticeCounts = (entries: readonly OrganizationNoticeEntry[]) =>
  `${plural(entries.length, 'user')} · ${plural(
    entries.reduce((total, entry) => total + entry.issues.length, 0),
    'document'
  )}`;

/** The three ways to contact users, each its own view of the Contact Users window. */
export type ContactView = 'individual' | 'organizations' | 'all';
const contactViews: {value: ContactView; label: string}[] = [
  {value: 'individual', label: 'Contact Individual Users'},
  {value: 'organizations', label: 'Contact Organizations'},
  {value: 'all', label: 'Contact All Users'}
];

export function MessageAutomation({
  systems,
  users,
  initialState,
  initialSystem,
  initialView = 'individual',
  onShareWithOrganizations,
  onRecordNotices,
  onOrganizationNotice,
  onIndividualDraft
}: {
  systems: SystemRecord[];
  users: UserRecord[];
  initialState: NotificationState;
  initialSystem: string;
  initialView?: ContactView;
  /** Opens Share with Organizations, which emails status to each organization's ISSM and ISSO. */
  onShareWithOrganizations?: () => void;
  onRecordNotices: (
    userIds: string[],
    state: NotificationState,
    artifact: string,
    batchNumber: number,
    batchTotal: number
  ) => Promise<void>;
  /** Prepares one organization's notice to its group email; resolves to the status message. */
  onOrganizationNotice: (organization: string, entries: OrganizationNoticeEntry[]) => Promise<string>;
  /** Prepares one user's draft about all of their outstanding requirements; resolves to the status message. */
  onIndividualDraft: (user: UserRecord, issues: NotificationIssue[]) => Promise<string>;
}) {
  // R.A.P.T.O.R. has one information system, so notices always cover it.
  const sys = initialSystem,
    [org, setOrg] = useState('all'),
    [state, setState] = useState<NotificationState>(initialState),
    [kind, setKind] = useState(() => notificationKindForState(initialState, artifactKinds[0], artifactKinds));
  const [draftStatus, setDraftStatus] = useState(''),
    [draftBusyIndex, setDraftBusyIndex] = useState<number | null>(null),
    [noticeBusy, setNoticeBusy] = useState(''),
    [allDocuments, setAllDocuments] = useState(false),
    [view, setView] = useState<ContactView>(initialView);
  const systemsById = new Map(systems.map(system => [system.id, system])),
    availableKinds = availableNotificationKinds(state, artifactKinds),
    selectedKind = notificationKindForState(state, kind, artifactKinds),
    organizations = Array.from(
      new Set(
        users
          .filter(u => !u.disabled && !systemsById.get(u.systemId)?.archived && (sys === 'all' || u.systemId === sys))
          .map(u => u.organization)
      )
    ).sort(),
    selectedOrg = org === 'all' || organizations.includes(org) ? org : 'all',
    asOf = new Date(),
    stateDescription = state === 'Due Within 30 Days' ? 'due within 30 days' : state.toLowerCase(),
    resultKey = `${state}:${selectedKind}:${sys}:${selectedOrg}`;
  const matching = users.filter(
      u =>
        !u.disabled &&
        !systemsById.get(u.systemId)?.archived &&
        (sys === 'all' || u.systemId === sys) &&
        (selectedOrg === 'all' || u.organization === selectedOrg) &&
        requiredKinds(u).includes(selectedKind) &&
        (state === 'Due Within 30 Days'
          ? isDueWithin30Days(u, selectedKind, asOf)
          : statusFor(u, selectedKind, asOf) === state)
    ),
    exempt = matching.filter(user => !!exceptionFor(user, selectedKind, asOf)),
    policies = systemsById.get(sys)?.organizationNoticePolicies ?? [],
    actionable = matching.filter(user => !exceptionFor(user, selectedKind, asOf)).map(user => ({user})),
    notices = actionable.filter(notice => !noticePolicyFor(policies, notice.user.organization)),
    organizationNotices = policies
      .map(policy => ({
        policy,
        users: actionable
          .filter(notice => noticePolicyFor(policies, notice.user.organization) === policy)
          .map(notice => notice.user)
      }))
      .filter(group => group.users.length),
    allDocumentNotices = overdueOrMissingNotices(systemsById.get(sys), users, selectedOrg, asOf),
    noticeGroups = allDocuments
      ? allDocumentNotices
      : organizationNotices.map(group => ({
          policy: group.policy,
          entries: group.users.map(user => ({user, issues: [{state, requirement: selectedKind}]}))
        })),
    withoutEmail = notices.filter(notice => !validEmail(notice.user.email.trim())).length;
  const recipients = Array.from(new Set(notices.map(n => n.user.email.trim().toLowerCase()).filter(validEmail))),
    templateType = notificationTemplateFor(state, selectedKind),
    templateFilename =
      templateType === 'user-agreement'
        ? userAgreementTemplateFilename
        : templateType === '8140-qualification-memo'
          ? qualificationMemoTemplatePattern
          : '',
    batches = Array.from(new Set(notices.map(notice => notice.user.systemId))).flatMap(systemId => {
      const systemNotices = notices.filter(notice => notice.user.systemId === systemId),
        systemRecipients = Array.from(
          new Set(systemNotices.map(notice => notice.user.email.trim()).filter(validEmail))
        );
      return notificationRecipientBatches(systemRecipients).map(emails => {
        const emailSet = new Set(emails.map(value => value.toLowerCase()));
        return {
          emails,
          notices: systemNotices.filter(notice => emailSet.has(notice.user.email.trim().toLowerCase())),
          systemIds: [systemId]
        };
      });
    }),
    issueCount = actionable.length;
  async function prepareOrganizationNotice(group: (typeof noticeGroups)[number]) {
    if (noticeBusy || draftBusyIndex !== null) return;
    setNoticeBusy(group.policy.organization);
    setDraftStatus(`Preparing the ${group.policy.organization} organization notice…`);
    try {
      setDraftStatus(await onOrganizationNotice(group.policy.organization, group.entries));
    } catch (error) {
      const reported = await reportOperationalError('Organization notice preparation failed.', error, sys, {
        fallback: 'The organization notice could not be prepared.'
      });
      setDraftStatus('The organization notice could not be prepared.');
      notify(reported.message, 'error', 'Organization Notice Failed');
    } finally {
      setNoticeBusy('');
    }
  }
  async function prepareIndividualDraft(user: UserRecord, issues: NotificationIssue[]) {
    try {
      return await onIndividualDraft(user, issues);
    } catch (error) {
      const reported = await reportOperationalError('Individual outstanding-requirements draft failed.', error, sys, {
        fallback: 'The Outlook draft could not be prepared.'
      });
      notify(reported.message, 'error', 'Outlook Draft Failed');
      throw new Error(reported.message);
    }
  }
  function changeState(next: NotificationState) {
    setState(next);
    setKind(current => notificationKindForState(next, current, artifactKinds));
  }
  async function openOutlook(batch: (typeof batches)[number], index: number) {
    if (draftBusyIndex !== null) return;
    const systemIds = batch.systemIds,
      systemName = systems.find(system => system.id === systemIds[0])?.name ?? 'Information System',
      subject = outlookDraftSubject('Action Required', systemName, selectedKind, state),
      body = notificationBody(state, selectedKind),
      mailto = `mailto:?bcc=${encodeURIComponent(batch.emails.join(';'))}&subject=${encodeURIComponent(subject)}&body=${encodeURIComponent(body)}`,
      unmapped = systemIds.filter(systemId => !rootFor(systemId));
    if (unmapped.length) {
      notify(
        `Map the system folder before opening this draft so its audit record can be written: ${unmapped.map(systemId => systems.find(system => system.id === systemId)?.name ?? systemId).join(', ')}.`,
        'warning',
        'Mapped Folder Required'
      );
      return;
    }
    setDraftBusyIndex(index);
    setDraftStatus(
      'Preparing and auditing the Outlook draft… A slow network share may take several minutes while notification history and its verified backup are saved.'
    );
    const action = `PREPARE OUTLOOK DRAFT BATCH ${index + 1} OF ${batches.length}: system ${systemName}; ${batch.emails.length} BCC recipients; ${batch.notices.length} ${stateDescription} ${selectedKind} records; organization ${selectedOrg}${templateType ? `; attached ${templateFilename}` : ''}`,
      activeSystemId = trackerWindow().__activeSystemId,
      sessionId = trackerWindow().__trackerSessionId ?? '',
      temporaryLeases: {systemId: string; root: StorageRoot}[] = [],
      draftRoot = rootFor(systemIds[0]);
    let openedByLauncher = false;
    try {
      if (systemIds.length !== 1)
        throw new Error('Each notification draft must contain recipients from exactly one information system.');
      if (templateType && (!draftRoot || !isPortableRoot(draftRoot)))
        throw new Error(
          'The portable Windows launcher is required to attach the requested Template-folder document. Open the packaged Windows application and try again.'
        );
      for (const systemId of systemIds) {
        if (systemId === activeSystemId) continue;
        const root = rootFor(systemId)!;
        if (!sessionId)
          throw new Error(
            `${systems.find(system => system.id === systemId)?.name ?? systemId} cannot be locked without an active session.`
          );
        const lease = await acquireLease(root, sessionId);
        if (!lease.acquired)
          throw new Error(
            `${systems.find(system => system.id === systemId)?.name ?? systemId}: ${leaseHolderMessage(lease)}`
          );
        temporaryLeases.push({systemId, root});
      }
      for (const systemId of systemIds)
        if (!(await appendAudit(action, systemId)))
          throw new Error(
            `The audit record could not be written for ${systems.find(system => system.id === systemId)?.name ?? systemId}.`
          );
      await onRecordNotices(
        batch.notices.map(notice => notice.user.id),
        state,
        selectedKind,
        index + 1,
        batches.length
      );
      if (draftRoot && isPortableRoot(draftRoot)) {
        const response = await portableRequest(draftRoot, 'outlook-draft', {
            method: 'POST',
            headers: {'Content-Type': 'application/json'},
            body: JSON.stringify({bcc: batch.emails.join(';'), subject, body, templateType, auditSystemIds: systemIds})
          }),
          result = await decodeJsonResponse(response, 'Notification Outlook draft', decodeOperationReceipt);
        openedByLauncher = true;
        setDraftStatus(
          `Outlook draft queued for ${systemName}${templateType ? ` with ${templateFilename} attached` : ''}${result.operationId ? ` · Operation ${result.operationId}` : ''}. It may take a moment for Outlook to display it.`
        );
      }
    } catch (error) {
      const targets = systemIds.length ? systemIds : activeSystemId ? [activeSystemId] : [],
        reports = await Promise.all(
          targets.map(systemId =>
            reportOperationalError('Notification draft preparation failed.', error, systemId, {
              fallback: 'The notification batch could not be audited or opened.'
            })
          )
        );
      setDraftStatus('The Outlook draft could not be prepared.');
      notify(
        reports[0]?.message ??
          detailedErrorMessage(
            'Notification draft preparation failed.',
            errorDetail(error, 'The notification batch could not be audited or opened.'),
            'unavailable'
          ),
        'error',
        'Outlook Draft Failed'
      );
      return;
    } finally {
      for (const lease of temporaryLeases.reverse())
        await releaseLease(lease.root, sessionId).catch(async error => {
          const reported = await reportOperationalError(
            `Temporary notification lease release failed for ${lease.systemId}.`,
            error,
            lease.systemId
          );
          notify(reported.message, 'error', 'Temporary Session Release Failed');
        });
      if (!openedByLauncher) setDraftBusyIndex(null);
    }
    if (!openedByLauncher) {
      setDraftStatus(
        'Opening the default email application. Rich yellow highlighting is available through the portable Windows launcher.'
      );
      window.location.assign(mailto);
    } else setTimeout(() => setDraftBusyIndex(null), 5000);
  }
  return (
    <>
      <p className="eyebrow">Compliance Follow-Up</p>
      <h2>Contact Users</h2>
      <OutlookSendFromSetting
        request={outlookRequest([sys, ...systems.map(s => s.id)].find(id => rootFor(id)) ?? '')}
      />
      <div className="form-grid">
        <label>
          Organization
          <select value={selectedOrg} disabled={view === 'all'} onChange={e => setOrg(e.target.value)}>
            <option value="all">All Organizations</option>
            {organizations.map(o => (
              <option key={o}>{o}</option>
            ))}
          </select>
        </label>
        <label>
          Compliance Status
          <select
            value={state}
            disabled={view === 'all'}
            onChange={e => changeState(e.target.value as NotificationState)}
          >
            <option>Missing</option>
            <option>Due Within 30 Days</option>
            <option>Overdue</option>
          </select>
        </label>
        <label>
          Artifact Type
          <select value={selectedKind} disabled={view === 'all'} onChange={e => setKind(e.target.value)}>
            {availableKinds.map(k => (
              <option key={k}>{k}</option>
            ))}
          </select>
        </label>
      </div>
      <div className="contact-views" role="group" aria-label="How to Contact">
        {contactViews.map(item => (
          <button
            key={item.value}
            type="button"
            aria-pressed={view === item.value}
            className={view === item.value ? 'selected' : ''}
            disabled={!!noticeBusy || draftBusyIndex !== null}
            onClick={() => {
              setView(item.value);
              setDraftStatus('');
            }}
          >
            {item.label}
          </button>
        ))}
      </div>
      {view === 'all' && (
        <p className="hint">
          The filters above do not apply here: this message goes to every active user, and to the group email of each
          organization that asked that its users not be emailed directly.
        </p>
      )}
      {view === 'individual' && (
        <>
          <h3>
            {state} {selectedKind}
          </h3>
          <p className="hint">
            One email to every user with {stateDescription} {selectedKind}, using the filters above. Recipients are
            split into safe-size BCC batches, and the System Name appears in every subject line. Every prepared draft
            batch receives a separate audit entry and dated entry in each affected User Record. The user-record notice
            clears automatically when that record or its evidence is updated. Active temporary exceptions remain visible
            but are excluded from drafts.
            {templateType ? ` Each draft has Template/${templateFilename} attached.` : ''}
          </p>
          <div className="message-summary" aria-live="polite">
            <strong>
              {recipients.length} Recipient{recipients.length === 1 ? '' : 's'} · {batches.length} Batch
              {batches.length === 1 ? '' : 'es'}
            </strong>
            <span>
              {issueCount} actionable record{issueCount === 1 ? '' : 's'}
              {exempt.length ? ` · ${exempt.length} active exception${exempt.length === 1 ? '' : 's'} excluded` : ''}
              {withoutEmail ? ` · ${withoutEmail} without a valid Official Email, not in any draft` : ''}
              {organizationNotices.length
                ? ` · ${organizationNotices.reduce((total, group) => total + group.users.length, 0)} in organization notices (Contact Organizations)`
                : ''}
            </span>
          </div>
        </>
      )}
      {view === 'organizations' && (
        <>
          {policies.length ? (
            <section className="organization-notices" aria-label="Organizations Not Emailed Directly">
              <p className="hint">
                These organizations asked that their users not be emailed directly. Each gets one draft to its group
                email with an Organization Notice (PDF) and a spreadsheet of its users attached
                {allDocuments
                  ? ', with the forms they need'
                  : templateType
                    ? `, with Template/${templateFilename}`
                    : ''}
                .
              </p>
              <label className="checkbox">
                <input
                  type="checkbox"
                  checked={allDocuments}
                  disabled={!!noticeBusy || draftBusyIndex !== null}
                  onChange={event => setAllDocuments(event.target.checked)}
                />
                Include All Overdue and Missing Documents
              </label>
              <p className="hint">
                {allDocuments
                  ? 'Each notice lists every overdue or missing document for each of the organization’s users, not only the artifact type selected above. Documents under an active exception are left out.'
                  : `Each notice lists only ${stateDescription} ${selectedKind}.`}
              </p>
              <div className="message-actions batch-actions">
                {noticeGroups.map(group => (
                  <button
                    className="primary"
                    disabled={!!noticeBusy || draftBusyIndex !== null}
                    key={group.policy.organization}
                    title={`To ${group.policy.groupEmails.join(', ')}`}
                    onClick={() => void prepareOrganizationNotice(group)}
                  >
                    {noticeBusy === group.policy.organization
                      ? 'Preparing…'
                      : `Prepare ${group.policy.organization} Notice (${allDocuments ? noticeCounts(group.entries) : group.entries.length})`}
                  </button>
                ))}
              </div>
              {!noticeGroups.length && (
                <p className="hint">
                  {allDocuments
                    ? 'No group-emailed organization has an overdue or missing document under these filters.'
                    : `No group-emailed organization has ${stateDescription} ${selectedKind}. Check Include All Overdue and Missing Documents to prepare notices for their other documents.`}
                </p>
              )}
            </section>
          ) : (
            <p className="hint">
              No organization has turned off Direct User Email. To send an organization one notice at its group email
              instead of emailing its users, turn off Direct User Email in Organization Contacts.
            </p>
          )}
          {onShareWithOrganizations && (
            <section className="change-box">
              <strong>Share Status with Organization Contacts</strong>
              <p className="hint">
                Email each organization its Compliance Snapshot, spreadsheet, or status file, addressed to its ISSM and
                ISSO, or to its group email when it has one.
              </p>
              <div className="message-actions">
                <button type="button" onClick={onShareWithOrganizations}>
                  Share with Organizations
                </button>
              </div>
            </section>
          )}
        </>
      )}
      {view === 'individual' && (
        <>
          <div className="message-actions batch-actions">
            {batches.map((batch, index) => (
              <button
                className="primary"
                disabled={draftBusyIndex !== null || !!noticeBusy}
                key={`${batch.systemIds.join('|')}:${batch.emails.join('|')}`}
                onClick={() => void openOutlook(batch, index)}
              >
                {draftBusyIndex === index
                  ? 'Preparing…'
                  : `Open Batch ${index + 1} of ${batches.length} (${batch.emails.length})`}
              </button>
            ))}
          </div>
        </>
      )}
      {draftStatus && view !== 'all' && (
        <p className="renamer-message" aria-live="polite">
          {draftStatus}
        </p>
      )}
      {view === 'individual' && (
        <>
          <div key={resultKey} className="message-list" aria-live="polite">
            {actionable.map(n => (
              <article key={`${selectedKind}:${n.user.systemId}:${n.user.id}`}>
                <div>
                  <strong>
                    {n.user.last}, {n.user.first}
                  </strong>
                  <small>
                    {n.user.email || 'No Official Email'} · {n.user.organization}
                  </small>
                </div>
                <div className="tags">
                  <span>{selectedKind}</span>
                  {noticePolicyFor(policies, n.user.organization) ? (
                    <span>Organization Notice</span>
                  ) : (
                    !validEmail(n.user.email.trim()) && <span>Not in a Draft</span>
                  )}
                </div>
              </article>
            ))}
            {exempt.map(user => {
              const item = exceptionFor(user, selectedKind, asOf)!;
              return (
                <article className="exempt" key={`exception:${selectedKind}:${user.systemId}:${user.id}`}>
                  <div>
                    <strong>
                      {user.last}, {user.first}
                    </strong>
                    <small>
                      {user.email || 'No Official Email'} · {user.organization} · Exception through{' '}
                      {calendarDateLabel(item.expiresOn)}
                    </small>
                  </div>
                  <div className="tags">
                    <span>Not Notified</span>
                  </div>
                </article>
              );
            })}
            {!matching.length && (
              <div className="empty">
                No users have {stateDescription} {selectedKind} under these filters.
              </div>
            )}
          </div>
          <IndividualOutstandingEmails
            system={systemsById.get(sys)}
            users={users}
            organization={selectedOrg}
            disabled={!!noticeBusy || draftBusyIndex !== null}
            onDraft={prepareIndividualDraft}
          />
        </>
      )}
      {view === 'all' && (
        <AllUsersEmail
          systems={systems}
          users={users}
          systemId={sys}
          request={outlookRequest(sys)}
          audit={appendAudit}
        />
      )}
    </>
  );
}
