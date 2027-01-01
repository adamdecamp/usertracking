'use client';

import {useState} from 'react';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders';
import {decodeOperationReceipt} from '../infrastructure/portable-contracts';
import {
  activeUsersWithoutEmail,
  allUsersEmailBatches,
  allUsersEmailBatchesByOrganization,
  groupEmailedOrganizations,
  allUsersEmailBody,
  allUsersEmailDetailLimit,
  allUsersEmailMessageLimit,
  allUsersEmailRequest,
  allUsersEmailSubject,
  allUsersEmailTags,
  allUsersEmailTopicLimit
} from '../application/all-users-email';
import type {OutlookDraftSubjectTag} from '../notification-utils';
import {batchLabel} from '../application/organization-batches';
import {copiesWait} from '../application/late-copies';
import type {SystemRecord, UserRecord} from '../domain/tracker-models';
import {StatusLine} from './StatusLine';

type DraftRequest = (action: 'outlook-draft', init?: RequestInit) => Promise<Response>;

/** One BCC-only Outlook draft per safe-size batch of every active user (not In Progress) in one information system. */
export function AllUsersEmail({
  systems,
  users,
  systemId,
  request,
  audit
}: {
  systems: readonly SystemRecord[];
  users: readonly UserRecord[];
  systemId: string;
  request?: DraftRequest | undefined;
  audit: (action: string, systemId: string) => Promise<boolean>;
}) {
  const [tag, setTag] = useState<OutlookDraftSubjectTag>('Notice'),
    [topic, setTopic] = useState(''),
    [detail, setDetail] = useState(''),
    [message, setMessage] = useState(''),
    [busy, setBusy] = useState<string | null>(null),
    [byOrganization, setByOrganization] = useState(false),
    [status, setStatus] = useState(''),
    [error, setError] = useState('');
  const system = systems.find(item => item.id === systemId && !item.archived);
  if (!system)
    return (
      <section className="outlook-intake" aria-label="Email All Active Users">
        <h3>Email All Active Users</h3>
        <p className="hint">Map the system folder to email all of this system&apos;s active users.</p>
      </section>
    );
  const policies = system.organizationNoticePolicies ?? [],
    plain = allUsersEmailBatches(users, system.id, policies),
    batches: {key: string; organization?: string; emails: string[]; number: number; total: number}[] = byOrganization
      ? allUsersEmailBatchesByOrganization(users, system.id, policies)
      : plain.map((emails, index) => ({key: emails.join('|'), emails, number: index + 1, total: plain.length})),
    grouped = groupEmailedOrganizations(users, system.id, policies).map(policy => policy.organization),
    recipients = batches.reduce((total, batch) => total + batch.emails.length, 0),
    unreachable = activeUsersWithoutEmail(users, system.id, policies),
    subject = allUsersEmailSubject(tag, system.name, topic, detail),
    ready = !!topic.trim() && busy === null;
  const open = async (batch: (typeof batches)[number]) => {
    // Before the audit line, which would tell of a draft that did not open.
    const waits = copiesWait(system.id);
    if (waits) {
      setStatus('');
      setError(waits);
      return;
    }
    setBusy(batch.key);
    setError('');
    setStatus('Auditing and preparing the Outlook draft…');
    try {
      const body = allUsersEmailBody(message);
      if (
        !(await audit(
          `PREPARE ALL ACTIVE USERS OUTLOOK DRAFT BATCH ${batch.number} OF ${batch.total}: system ${system.name}; ${batch.emails.length} BCC recipients${batch.organization ? `; organization ${batch.organization}` : ''}${grouped.length ? `; group email instead of users for ${grouped.join(', ')}` : ''}; subject ${subject}`,
          system.id
        ))
      )
        throw new Error('The audit record could not be written, so no draft was opened.');
      if (request) {
        const result = await decodeJsonResponse(
          await request('outlook-draft', {
            method: 'POST',
            headers: {'Content-Type': 'application/json'},
            body: allUsersEmailRequest(batch.emails, subject, body, system.id)
          }),
          'All active users Outlook draft',
          decodeOperationReceipt
        );
        setStatus(
          `${batch.organization ? `${batch.organization} ` : ''}Batch ${batch.number} of ${batch.total} opening in Outlook with ${batch.emails.length} BCC recipients${result.operationId ? ` · Operation ${result.operationId}` : ''}. Review it before sending.`
        );
      } else {
        window.location.assign(
          `mailto:?bcc=${encodeURIComponent(batch.emails.join(';'))}&subject=${encodeURIComponent(subject)}&body=${encodeURIComponent(body)}`
        );
        setStatus(
          `${batch.organization ? `${batch.organization} ` : ''}Batch ${batch.number} of ${batch.total} opened in the default email application with ${batch.emails.length} BCC recipients.`
        );
      }
    } catch (caught) {
      setStatus('');
      setError(caught instanceof Error ? caught.message : 'The Outlook draft could not be prepared.');
    } finally {
      setBusy(null);
    }
  };
  return (
    <section className="outlook-intake" aria-label="Email All Active Users">
      <h3>Email All Active Users</h3>
      <p className="hint">
        Prepares Outlook drafts to every active user of {system.name}; users whose account is still In Progress are left
        out. Every address goes in BCC, so recipients never see each other, and large lists are split into batches of up
        to 40. Each batch is audited, and you review and send every draft yourself.
        {grouped.length
          ? ` ${grouped.join(', ')} asked that ${grouped.length === 1 ? 'its' : 'their'} users not be emailed directly, so ${grouped.length === 1 ? 'its group email gets' : 'their group emails get'} the message once instead.`
          : ''}
      </p>
      <div className="form-grid">
        <label>
          <span>Subject Tag</span>
          <select
            aria-label="Subject Tag"
            value={tag}
            onChange={event => setTag(event.target.value as OutlookDraftSubjectTag)}
          >
            {allUsersEmailTags.map(value => (
              <option key={value}>{value}</option>
            ))}
          </select>
        </label>
        <label>
          <span>Topic</span>
          <input
            aria-label="Topic"
            value={topic}
            maxLength={allUsersEmailTopicLimit}
            placeholder="System Maintenance"
            onChange={event => setTopic(event.target.value)}
          />
        </label>
        <label>
          <span>Detail (Optional)</span>
          <input
            aria-label="Detail"
            value={detail}
            maxLength={allUsersEmailDetailLimit}
            placeholder="15 DEC 2026"
            onChange={event => setDetail(event.target.value)}
          />
        </label>
      </div>
      <label className="all-users-message">
        <span>Message (Optional; you can also write it in Outlook)</span>
        <textarea
          aria-label="Message"
          rows={4}
          maxLength={allUsersEmailMessageLimit}
          value={message}
          onChange={event => setMessage(event.target.value)}
        />
      </label>
      <p className="hint">
        <b>Subject:</b> {subject}
      </p>
      <label className="checkbox">
        <input
          type="checkbox"
          checked={byOrganization}
          disabled={busy !== null}
          onChange={event => setByOrganization(event.target.checked)}
        />
        Batch by Organization
      </label>
      {byOrganization && (
        <p className="hint">
          Each BCC batch holds one organization&apos;s users, or its group email when it asked that its users not be
          emailed directly.
        </p>
      )}
      <div className="message-summary" aria-live="polite">
        <strong>
          {recipients} Recipient{recipients === 1 ? '' : 's'} · {batches.length} Batch{batches.length === 1 ? '' : 'es'}
        </strong>
        {unreachable > 0 && (
          <span>
            {unreachable} active user{unreachable === 1 ? ' has' : 's have'} no valid Official Email and will not be
            included
          </span>
        )}
      </div>
      {!topic.trim() && batches.length > 0 && <p className="hint">Enter a topic to open the drafts.</p>}
      <div className="message-actions batch-actions">
        {batches.map(batch => (
          <button type="button" className="primary" disabled={!ready} key={batch.key} onClick={() => void open(batch)}>
            {busy === batch.key ? 'Preparing…' : batchLabel(batch)}
          </button>
        ))}
      </div>
      {!batches.length && <p className="hint">No active user of {system.name} has a valid Official Email.</p>}
      <StatusLine message={status} />
      {error && (
        <p className="restore-warning" role="alert">
          {error}
        </p>
      )}
    </section>
  );
}
