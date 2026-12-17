'use client';

import {useState} from 'react';
import type {SystemRecord, UserRecord} from '../domain/tracker-models';
import type {NotificationIssue} from '../notification-utils';
import {individualOutstandingDrafts} from '../application/outstanding-requirements';
import {isInProgressUser} from '../domain/user-account-status';
import {StatusLine} from './StatusLine';

const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;

/**
 * One Outlook draft per user listing every requirement they still owe, prepared one at a time.
 * Each draft goes through the same path as the User Record's own email: audited, recorded in the
 * User Record history, and attached to any templates the requirements need. Nothing is sent.
 */
export function IndividualOutstandingEmails({
  system,
  users,
  organization,
  disabled,
  onDraft
}: {
  system: SystemRecord | undefined;
  users: UserRecord[];
  organization: string;
  disabled: boolean;
  onDraft: (user: UserRecord, issues: NotificationIssue[]) => Promise<string>;
}) {
  const [busy, setBusy] = useState(''),
    [prepared, setPrepared] = useState<string[]>([]),
    [status, setStatus] = useState(''),
    {ready, withoutEmail} = individualOutstandingDrafts(system, users, organization),
    remaining = ready.filter(entry => !prepared.includes(entry.user.id)),
    [nextEntry] = remaining;
  async function prepare(entry: (typeof ready)[number]) {
    if (busy || disabled) return;
    setBusy(entry.user.id);
    setStatus(`Preparing the draft to ${entry.user.first} ${entry.user.last}…`);
    try {
      setStatus(await onDraft(entry.user, entry.issues));
      setPrepared(current => [...current, entry.user.id]);
    } catch (error) {
      setStatus(error instanceof Error ? error.message : 'The Outlook draft could not be prepared.');
    } finally {
      setBusy('');
    }
  }
  return (
    <section className="outlook-intake" aria-label="Email Each User All Outstanding Requirements">
      <h3>Email Each User All Outstanding Requirements</h3>
      <p className="hint">
        Prepares one Outlook draft per user listing every requirement that is missing, overdue, or due within 30 days,
        with the needed forms attached. Drafts open one at a time for review; nothing is sent automatically. Each is
        audited and noted in the User Record. Missing or overdue items under an active exception are left out. Users in
        an organization emailed as a group get its notice instead. In Progress users, whose account is still being
        created through an open SAAR request, are included without the SAAR; one in an organization emailed as a group
        is not emailed, because organization notices leave In Progress users out.
      </p>
      {ready.length ? (
        <>
          <div className="message-summary" aria-live="polite">
            <strong>
              {plural(remaining.length, 'draft')} to prepare
              {prepared.length ? ` · ${prepared.length} prepared` : ''}
            </strong>
            {withoutEmail.length > 0 && (
              <span>{plural(withoutEmail.length, 'user')} without a valid Official Email, not emailed</span>
            )}
          </div>
          <div className="message-actions batch-actions">
            <button
              className="primary"
              disabled={!!busy || disabled || !nextEntry}
              onClick={() => {
                if (nextEntry) void prepare(nextEntry);
              }}
            >
              {busy
                ? 'Preparing…'
                : nextEntry
                  ? `Prepare Next Draft: ${nextEntry.user.last}, ${nextEntry.user.first} (${plural(nextEntry.issues.length, 'requirement')})`
                  : 'All Drafts Prepared'}
            </button>
          </div>
          <div className="message-list">
            {ready.map(entry => (
              <article key={entry.user.id}>
                <div>
                  <strong>
                    {entry.user.last}, {entry.user.first}
                  </strong>
                  <small>
                    {entry.user.email} · {entry.user.organization} ·{' '}
                    {isInProgressUser(entry.user) ? 'In Progress · ' : ''}
                    {entry.issues.map(issue => `${issue.requirement} (${issue.state})`).join(', ')}
                  </small>
                </div>
                <div className="tags">
                  {prepared.includes(entry.user.id) ? (
                    <span>Draft Prepared</span>
                  ) : (
                    <button disabled={!!busy || disabled} onClick={() => void prepare(entry)}>
                      {busy === entry.user.id ? 'Preparing…' : 'Prepare Draft'}
                    </button>
                  )}
                </div>
              </article>
            ))}
          </div>
        </>
      ) : (
        <p className="hint">
          No user {organization === 'all' ? '' : `in ${organization} `}has an outstanding requirement to email.
          {withoutEmail.length
            ? ` ${plural(withoutEmail.length, 'user')} with outstanding requirements ${withoutEmail.length === 1 ? 'has' : 'have'} no valid Official Email.`
            : ''}
        </p>
      )}
      <StatusLine message={status} />
    </section>
  );
}
