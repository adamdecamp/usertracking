'use client';

import {useEffect, useRef, useState} from 'react';
import {useMarkSaved} from './AccessibleModal';
import {requestConfirmation} from './ConfirmationCenter';
import {
  noticePolicyFor,
  noticePolicyLimits,
  normalizeNoticePolicy,
  parseGroupEmails,
  withNoticePolicy,
  type OrganizationNoticePolicy
} from '../domain/organization-notice-policy';

type Draft = {organization: string; emails: string; existing: boolean};

/**
 * Per organization: whether its users may be emailed directly. An organization
 * that asked not to be gets its notices as one package sent to its group email.
 */
export function OrganizationNoticePolicies({
  organizations,
  policies,
  onSave,
  readOnly = false
}: {
  organizations: readonly string[];
  policies: readonly OrganizationNoticePolicy[];
  onSave: (policies: OrganizationNoticePolicy[]) => Promise<void>;
  readOnly?: boolean;
}) {
  const [draft, setDraft] = useState<Draft>(),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [status, setStatus] = useState(''),
    markSaved = useMarkSaved(),
    formRef = useRef<HTMLFormElement>(null),
    statusRef = useRef<HTMLParagraphElement>(null),
    opener = useRef<HTMLElement | null>(null),
    draftOpen = !!draft,
    draftWasOpen = useRef(false);
  // The form opens below the whole list, so it is scrolled to and its field takes the keyboard; closing it hands
  // the keyboard back to the organization's button, or to the status line when that button is gone.
  useEffect(() => {
    if (draftOpen) {
      formRef.current?.querySelector<HTMLInputElement>('input')?.focus();
      formRef.current?.scrollIntoView?.({block: 'nearest'});
    } else if (draftWasOpen.current) (opener.current?.isConnected ? opener.current : statusRef.current)?.focus();
    draftWasOpen.current = draftOpen;
  }, [draftOpen]);
  const allOrganizations = Array.from(new Set([...organizations, ...policies.map(policy => policy.organization)])).sort(
    (left, right) => left.localeCompare(right)
  );
  const save = async (next: OrganizationNoticePolicy[], done: string) => {
    setBusy(true);
    setError('');
    setStatus('');
    try {
      await onSave(next);
      markSaved(formRef.current);
      setDraft(undefined);
      setStatus(done);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The setting could not be saved.');
    } finally {
      setBusy(false);
    }
  };
  const start = (organization: string) => {
    const policy = noticePolicyFor(policies, organization);
    opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setError('');
    setStatus('');
    setDraft({organization, emails: policy?.groupEmails.join('; ') ?? '', existing: !!policy});
  };
  const submit = () => {
    if (!draft) return;
    try {
      const policy = normalizeNoticePolicy(
          {organization: draft.organization, groupEmails: parseGroupEmails(draft.emails)},
          allOrganizations
        ),
        previous = noticePolicyFor(policies, policy.organization);
      if (previous && previous.groupEmails.join(',') === policy.groupEmails.join(',')) {
        markSaved(formRef.current);
        setDraft(undefined);
        setStatus(`No changes to save for ${policy.organization}.`);
        return;
      }
      void save(
        withNoticePolicy(policies, policy.organization, policy),
        `${policy.organization} users will not be emailed directly. Notices go to ${policy.groupEmails.join(', ')}.`
      );
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The setting is incomplete.');
    }
  };
  const allow = async (policy: OrganizationNoticePolicy) => {
    if (
      await requestConfirmation({
        title: `Email ${policy.organization} users directly again?`,
        summary: `Notices for ${policy.organization} users will go to each user's Official Email instead of ${policy.groupEmails.join(', ')}. The change is saved to the local copy and audited.`,
        confirmLabel: 'Email Users Directly',
        danger: true
      })
    )
      void save(
        withNoticePolicy(policies, policy.organization, undefined),
        `${policy.organization} users can be emailed directly again.`
      );
  };
  return (
    <section className="organization-contacts" aria-label="Direct User Email">
      <h3>Direct User Email</h3>
      <p className="hint">
        An organization can ask that its users not be emailed directly. Notices for its users then go to its group email
        as one package: a PDF report and a CSV of each user&apos;s missing, due, and overdue documents, with the
        applicable templates.
      </p>
      {!allOrganizations.length && <p className="hint">Create an organization before changing this setting.</p>}
      <div className="system-list">
        {allOrganizations.map(organization => {
          const policy = noticePolicyFor(policies, organization);
          return (
            <div key={organization}>
              <div>
                <strong>{organization}</strong>
                {policy ? (
                  <small>Users not emailed directly · Notices to {policy.groupEmails.join(', ')}</small>
                ) : (
                  <small>Users emailed directly</small>
                )}
              </div>
              {!readOnly && (
                <div className="directory-actions">
                  <button type="button" disabled={busy} onClick={() => start(organization)}>
                    {policy ? 'Change Group Email' : 'Stop Direct Email'}
                  </button>
                  {policy && (
                    <button type="button" disabled={busy} onClick={() => void allow(policy)}>
                      Email Users Directly
                    </button>
                  )}
                </div>
              )}
            </div>
          );
        })}
      </div>
      {draft && !readOnly && (
        <form
          noValidate
          className="organization-contact-form"
          ref={formRef}
          onSubmit={event => {
            event.preventDefault();
            if (!busy) submit();
          }}
        >
          <div className="form-grid">
            <label>
              <span>
                Group Email for {draft.organization}
                <span className="required-marker">(required)</span>
              </span>
              <input
                aria-required="true"
                value={draft.emails}
                placeholder="org-accounts@example.mil"
                maxLength={noticePolicyLimits.emails * (noticePolicyLimits.email + 2)}
                onChange={event => setDraft(current => current && {...current, emails: event.target.value})}
              />
              <small className="hint">
                Up to {noticePolicyLimits.emails} addresses, separated by semicolons. All go on the To line.
              </small>
            </label>
          </div>
          <div className="form-actions">
            <button
              type="button"
              disabled={busy}
              onClick={() => {
                markSaved(formRef.current);
                setDraft(undefined);
              }}
            >
              Cancel
            </button>
            <button type="submit" className="primary" disabled={busy}>
              {draft.existing ? 'Save Group Email' : 'Stop Direct Email'}
            </button>
          </div>
        </form>
      )}
      {/* Always on the page, empty until there is news, so a screen reader hears the line when it is filled. */}
      <p className="dialog-message ok" role="status" ref={statusRef} tabIndex={-1}>
        {status}
      </p>
      {error && (
        <p className="dialog-message error" role="alert">
          {error}
        </p>
      )}
    </section>
  );
}
