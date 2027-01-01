'use client';

import {useMemo, useState} from 'react';
import {notify} from './NotificationCenter';
import {OutlookSendFromSetting} from './OutlookSendFromSetting';
import {AllUsersEmail} from './AllUsersEmail';
import {IndividualOutstandingEmails} from './IndividualOutstandingEmails';
import {detailedErrorMessage, errorDetail} from '../error-utils';
import {artifactKinds} from '../filename-utils';
import {calendarDateLabel} from '../compliance-time-zone';
import {gapExceptionFor, isDueWithin30Days, requiredKinds, statusFor} from '../user-status-utils';
import {
  availableNotificationKinds,
  groupOutstandingNotificationBody,
  notificationBody,
  outlookDraftSubject,
  notificationKindForState,
  notificationTemplateFor,
  qualificationMemoTemplatePattern,
  userAgreementTemplateFilename,
  type NotificationIssue,
  type NotificationState,
  type NotificationTemplate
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
import {directOverdueOrMissing, overdueOrMissingNotices} from '../application/outstanding-requirements';
import {hasActiveAccount} from '../domain/user-account-status';
import {batchByOrganization, batchLabel} from '../application/organization-batches';
import {copiesWait} from '../application/late-copies';
import {StatusLine} from './StatusLine';

const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;
/** "3 users · 5 documents" for a notice that covers every overdue or missing document. */
const noticeCounts = (entries: readonly OrganizationNoticeEntry[]) =>
  `${plural(entries.length, 'user')} · ${plural(
    entries.reduce((total, entry) => total + entry.issues.length, 0),
    'document'
  )}`;

/** One BCC draft: its recipients, the users it covers, and its number within its organization or the whole list. */
type DraftBatch = {
  key: string;
  organization?: string;
  emails: string[];
  notices: {user: UserRecord; issues?: NotificationIssue[]}[];
  systemIds: string[];
  number: number;
  total: number;
  /** True when the batch covers each user's overdue and missing documents rather than the selected type. */
  allIssues?: boolean;
};

function BatchButtons({
  batches,
  busyKey,
  disabled,
  onOpen
}: {
  batches: readonly DraftBatch[];
  busyKey: string | null;
  disabled: boolean;
  onOpen: (batch: DraftBatch) => Promise<void>;
}) {
  return (
    <div className="message-actions batch-actions">
      {batches.map(batch => (
        <button
          className="primary"
          disabled={busyKey !== null || disabled}
          key={batch.key}
          onClick={() => void onOpen(batch)}
        >
          {busyKey === batch.key ? 'Preparing…' : batchLabel(batch)}
        </button>
      ))}
    </div>
  );
}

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
  initialView?: ContactView | undefined;
  /** Opens Share with Organizations, which emails status to each organization's ISSM and ISSO. */
  onShareWithOrganizations?: (() => void) | undefined;
  onRecordNotices: (
    userIds: string[],
    state: NotificationState,
    artifact: string,
    batchNumber: number,
    batchTotal: number,
    /** For a batch about all overdue and missing documents: each user's own requirements, for their history. */
    issuesById?: ReadonlyMap<string, readonly NotificationIssue[]>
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
    [draftBusyKey, setDraftBusyKey] = useState<string | null>(null),
    [noticeBusy, setNoticeBusy] = useState(''),
    [allDocuments, setAllDocuments] = useState(false),
    [view, setView] = useState<ContactView>(initialView),
    [byOrganization, setByOrganization] = useState(false);
  // The user scan, statuses, exceptions and notice policies are worked out once per change to the data or
  // filters (and at most once a minute for the date), not again on every status or busy-flag render.
  const minute = Math.floor(new Date().getTime() / 60_000),
    availableKinds = availableNotificationKinds(state, artifactKinds),
    selectedKind = notificationKindForState(state, kind, artifactKinds),
    stateDescription = state === 'Due Within 30 Days' ? 'due within 30 days' : state.toLowerCase();
  const {
    systemsById,
    organizations,
    selectedOrg,
    asOf,
    matching,
    exempt,
    policies,
    actionable,
    notices,
    organizationNotices,
    allDocumentNotices,
    allDocumentUsers
  } = useMemo(() => {
    const systemsById = new Map(systems.map(system => [system.id, system])),
      organizations = Array.from(
        new Set(
          users
            // An organization whose only enabled users are In Progress stays listed: Email Each User includes them.
            .filter(u => !u.disabled && !systemsById.get(u.systemId)?.archived && (sys === 'all' || u.systemId === sys))
            .map(u => u.organization)
        )
      ).sort(),
      selectedOrg = org === 'all' || organizations.includes(org) ? org : 'all',
      asOf = new Date(minute * 60_000);
    // Group and automated mail reach only users whose account exists, never an In Progress user.
    const matching = users.filter(
        u =>
          hasActiveAccount(u) &&
          !systemsById.get(u.systemId)?.archived &&
          (sys === 'all' || u.systemId === sys) &&
          (selectedOrg === 'all' || u.organization === selectedOrg) &&
          requiredKinds(u).includes(selectedKind) &&
          (state === 'Due Within 30 Days'
            ? isDueWithin30Days(u, selectedKind, asOf)
            : statusFor(u, selectedKind, asOf) === state)
      ),
      excepted = new Set(matching.filter(user => !!gapExceptionFor(user, selectedKind, asOf))),
      exempt = matching.filter(user => excepted.has(user)),
      policies = systemsById.get(sys)?.organizationNoticePolicies ?? [],
      actionable = matching.filter(user => !excepted.has(user)).map(user => ({user})),
      policyOf = new Map(actionable.map(notice => [notice.user, noticePolicyFor(policies, notice.user.organization)])),
      notices = actionable.filter(notice => !policyOf.get(notice.user)),
      organizationNotices = policies
        .map(policy => ({
          policy,
          users: actionable.filter(notice => policyOf.get(notice.user) === policy).map(notice => notice.user)
        }))
        .filter(group => group.users.length),
      allDocumentNotices = allDocuments ? overdueOrMissingNotices(systemsById.get(sys), users, selectedOrg, asOf) : [],
      allDocumentUsers = allDocuments ? directOverdueOrMissing(systemsById.get(sys), users, selectedOrg, asOf) : [];
    return {
      systemsById,
      organizations,
      selectedOrg,
      asOf,
      matching,
      exempt,
      policies,
      actionable,
      notices,
      organizationNotices,
      allDocumentNotices,
      allDocumentUsers
    };
  }, [users, systems, sys, org, selectedKind, state, allDocuments, minute]);
  const resultKey = `${state}:${selectedKind}:${sys}:${selectedOrg}`,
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
    systemIdsOf = (items: readonly {user: UserRecord}[]) => Array.from(new Set(items.map(item => item.user.systemId))),
    plainBatches = systemIdsOf(notices).flatMap(systemId => {
      const systemNotices = notices.filter(notice => notice.user.systemId === systemId),
        systemRecipients = Array.from(
          new Set(systemNotices.map(notice => notice.user.email.trim()).filter(validEmail))
        );
      return notificationRecipientBatches(systemRecipients).map(emails => {
        const emailSet = new Set(emails.map(value => value.toLowerCase()));
        return {
          key: `${systemId}:${emails.join('|')}`,
          emails,
          notices: systemNotices.filter(notice => emailSet.has(notice.user.email.trim().toLowerCase())),
          systemIds: [systemId]
        };
      });
    }),
    /** BCC batches holding one organization's users each; allIssues batches cover every overdue or missing document. */
    byOrganizationBatches = (items: readonly {user: UserRecord; issues?: NotificationIssue[]}[], allIssues: boolean) =>
      systemIdsOf(items).flatMap(systemId =>
        batchByOrganization(
          items.filter(item => item.user.systemId === systemId),
          item => item.user.organization,
          item => item.user.email
        ).map((batch): DraftBatch => ({
          key: `${systemId}:${allIssues ? 'all' : 'one'}:${batch.key}`,
          organization: batch.organization,
          emails: batch.emails,
          notices: batch.items,
          systemIds: [systemId],
          number: batch.number,
          total: batch.total,
          allIssues
        }))
      ),
    batches: DraftBatch[] = byOrganization
      ? byOrganizationBatches(notices, false)
      : plainBatches.map((batch, index) => ({...batch, number: index + 1, total: plainBatches.length})),
    organizationUserBatches = allDocuments
      ? byOrganizationBatches(allDocumentUsers, true)
      : byOrganizationBatches(notices, false),
    issueCount = actionable.length;
  async function prepareOrganizationNotice(group: (typeof noticeGroups)[number]) {
    if (noticeBusy || draftBusyKey !== null) return;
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
  async function openOutlook(batch: DraftBatch) {
    if (draftBusyKey !== null) return;
    const systemIds = batch.systemIds,
      systemName = systems.find(system => system.id === systemIds[0])?.name ?? 'Information System',
      batchIssues = batch.allIssues ? batch.notices.flatMap(notice => notice.issues ?? []) : [],
      requirements = Array.from(new Set(batchIssues.map(issue => issue.requirement))).sort(),
      templateTypes = batch.allIssues
        ? Array.from(
            new Set(
              batchIssues
                .map(issue => notificationTemplateFor(issue.state, issue.requirement))
                .filter((value): value is Exclude<NotificationTemplate, null> => value !== null)
            )
          )
        : templateType
          ? [templateType]
          : [],
      subject = outlookDraftSubject(
        'Action Required',
        systemName,
        batch.allIssues ? 'Account Documents' : selectedKind,
        batch.allIssues ? 'Overdue or Missing' : state
      ),
      body = batch.allIssues ? groupOutstandingNotificationBody(batchIssues) : notificationBody(state, selectedKind),
      mailto = `mailto:?bcc=${encodeURIComponent(batch.emails.join(';'))}&subject=${encodeURIComponent(subject)}&body=${encodeURIComponent(body)}`,
      unmapped = systemIds.filter(systemId => !rootFor(systemId));
    if (unmapped.length) {
      notify(
        `Map the system folder before opening this draft so its audit record can be written: ${unmapped.map(systemId => systems.find(system => system.id === systemId)?.name ?? systemId).join(', ')}.`,
        'warning',
        'System Folder Required'
      );
      return;
    }
    // Before the audit line and the entries in the records, which would tell of a draft that did not open.
    const waits = systemIds.map(copiesWait).find(Boolean);
    if (waits) {
      notify(waits, 'warning');
      return;
    }
    setDraftBusyKey(batch.key);
    setDraftStatus(
      'Preparing and auditing the Outlook draft… On a slow network share, saving notification history and its verified backup can take several minutes.'
    );
    const action = batch.allIssues
        ? `PREPARE OUTLOOK DRAFT BATCH ${batch.number} OF ${batch.total}: system ${systemName}; ${batch.emails.length} BCC recipients; ${batch.notices.length} users with overdue or missing documents (${requirements.join(', ')}); organization ${batch.organization ?? selectedOrg}; managed templates ${templateTypes.length ? templateTypes.join(', ') : 'none'}`
        : `PREPARE OUTLOOK DRAFT BATCH ${batch.number} OF ${batch.total}: system ${systemName}; ${batch.emails.length} BCC recipients; ${batch.notices.length} ${stateDescription} ${selectedKind} records; organization ${batch.organization ?? selectedOrg}${templateType ? `; attached ${templateFilename}` : ''}`,
      activeSystemId = trackerWindow().__activeSystemId,
      sessionId = trackerWindow().__trackerSessionId ?? '',
      temporaryLeases: {systemId: string; root: StorageRoot}[] = [],
      draftRoot = rootFor(systemIds[0]);
    let openedByLauncher = false;
    try {
      if (systemIds.length !== 1)
        throw new Error('Each notification draft must contain recipients from exactly one information system.');
      if (templateTypes.length && (!draftRoot || !isPortableRoot(draftRoot)))
        throw new Error(
          'Attaching the Template-folder document requires R.A.P.T.O.R. opened from its Windows launcher. Open it there and try again.'
        );
      for (const systemId of systemIds) {
        if (systemId === activeSystemId) continue;
        const root = rootFor(systemId)!;
        if (!sessionId)
          throw new Error(
            `${systems.find(system => system.id === systemId)?.name ?? systemId} cannot take Full Access without an active session.`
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
        batch.number,
        batch.total,
        batch.allIssues ? new Map(batch.notices.map(notice => [notice.user.id, notice.issues ?? []])) : undefined
      );
      if (draftRoot && isPortableRoot(draftRoot)) {
        const response = await portableRequest(draftRoot, 'outlook-draft', {
            method: 'POST',
            headers: {'Content-Type': 'application/json'},
            body: JSON.stringify({bcc: batch.emails.join(';'), subject, body, templateTypes, auditSystemIds: systemIds})
          }),
          result = await decodeJsonResponse(response, 'Notification Outlook draft', decodeOperationReceipt);
        openedByLauncher = true;
        const attached = batch.allIssues
          ? templateTypes.length
            ? ` with ${plural(templateTypes.length, 'template')} attached`
            : ''
          : templateType
            ? ` with ${templateFilename} attached`
            : '';
        setDraftStatus(
          `Opening the Outlook draft for ${batch.organization ? `${batch.organization} on ` : ''}${systemName}${attached}${result.operationId ? ` · Operation ${result.operationId}` : ''}. It can take a moment to appear in Outlook.`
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
            `Temporary Full Access for ${systems.find(system => system.id === lease.systemId)?.name ?? lease.systemId} could not be released after the notification draft.`,
            error,
            lease.systemId
          );
          notify(reported.message, 'error', 'Full Access Not Released');
        });
      if (!openedByLauncher) setDraftBusyKey(null);
    }
    if (!openedByLauncher) {
      setDraftStatus(
        'Opening the draft in the default email application. Yellow highlighting is available only when R.A.P.T.O.R. is opened from its Windows launcher.'
      );
      window.location.assign(mailto);
    } else setTimeout(() => setDraftBusyKey(null), 5000);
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
          Document Type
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
            disabled={!!noticeBusy || draftBusyKey !== null}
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
          The filters above do not apply here: this message goes to every active user (never a user whose account is
          still In Progress), and to the group email of each organization that asked that its users not be emailed
          directly.
        </p>
      )}
      {view === 'individual' && (
        <>
          <h3>
            {state} {selectedKind}
          </h3>
          <p className="hint">
            Prepares BCC drafts to every user with {stateDescription} {selectedKind} under the filters above, in batches
            with the system name in each subject. Each draft is noted in the audit log and on each user’s record until
            that record is updated. Users whose missing or overdue item is under an active exception are left out.
            {templateType ? ` Each draft has Template/${templateFilename} attached.` : ''}
          </p>
          <div className="message-summary" aria-live="polite">
            <strong>
              {recipients.length} Recipient{recipients.length === 1 ? '' : 's'} · {batches.length} Batch
              {batches.length === 1 ? '' : 'es'}
            </strong>
            <span>
              {issueCount} user{issueCount === 1 ? '' : 's'} to contact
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
          <label className="checkbox">
            <input
              type="checkbox"
              checked={allDocuments}
              disabled={!!noticeBusy || draftBusyKey !== null}
              onChange={event => setAllDocuments(event.target.checked)}
            />
            Include All Overdue and Missing Documents
          </label>
          <p className="hint">
            {allDocuments
              ? 'Each batch and notice covers every overdue or missing document of each user, not only the document type selected above. Documents under an active exception are left out.'
              : `Each batch and notice covers only ${stateDescription} ${selectedKind}.`}
          </p>
          <section className="change-box" aria-label="Email Each Organization's Users">
            <strong>Email Each Organization&apos;s Users</strong>
            <p className="hint">
              BCC drafts to the users of each organization that is emailed directly, one organization per batch.
              {allDocuments
                ? ' Each draft lists the overdue or missing documents found in that batch and asks each user to check which apply to them, with the forms they need attached. Each user’s record lists only that user’s own documents.'
                : ''}
            </p>
            <BatchButtons
              batches={organizationUserBatches}
              busyKey={draftBusyKey}
              disabled={!!noticeBusy}
              onOpen={openOutlook}
            />
            {!organizationUserBatches.length && (
              <p className="hint">
                {allDocuments
                  ? 'No directly emailed user has an overdue or missing document under these filters.'
                  : `No directly emailed user has ${stateDescription} ${selectedKind} under these filters.`}
              </p>
            )}
          </section>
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
              <div className="message-actions batch-actions">
                {noticeGroups.map(group => (
                  <button
                    className="primary"
                    disabled={!!noticeBusy || draftBusyKey !== null}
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
                Email each organization its Compliance Snapshot, spreadsheet, or Organization Status File, addressed to
                its ISSM and ISSO, or to its group email when it has one.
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
          <label className="checkbox">
            <input
              type="checkbox"
              checked={byOrganization}
              disabled={draftBusyKey !== null || !!noticeBusy}
              onChange={event => setByOrganization(event.target.checked)}
            />
            Batch by Organization
          </label>
          <p className="hint">
            {byOrganization
              ? 'Each BCC batch holds the users of one organization, so each organization’s users get their own drafts.'
              : 'BCC batches mix users from every selected organization.'}
          </p>
          <BatchButtons batches={batches} busyKey={draftBusyKey} disabled={!!noticeBusy} onOpen={openOutlook} />
        </>
      )}
      <StatusLine message={view !== 'all' ? draftStatus : ''} />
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
              const item = gapExceptionFor(user, selectedKind, asOf)!;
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
            disabled={!!noticeBusy || draftBusyKey !== null}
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
