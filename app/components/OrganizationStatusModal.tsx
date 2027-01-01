'use client';

import {useState} from 'react';
import type {SystemRecord, UserRecord} from '../domain/tracker-models';
import {
  createEncryptedOrganizationStatusPackage,
  createOrganizationStatusPackage
} from '../organization-status-package';
import {organizationRecipients} from '../application/organization-report-email';
import {
  organizationStatusEmail,
  organizationStatusFilename,
  organizationStatusPayload,
  organizationStatusUsers
} from '../application/organization-share-email';
import {copiesWait} from '../application/late-copies';
import {isInProgressUser} from '../domain/user-account-status';
import type {OrganizationServices} from './organization-services';
import {StatusLine} from './StatusLine';

const validEmail = (value: string) => value.length <= 254 && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);
/**
 * The organization's first recorded ISSO email, so the operator does not have to retype it, or its group email
 * when it turned off Direct User Email.
 */
const issoFor = (system: SystemRecord, organization: string) =>
  organizationRecipients(system.organizationContacts ?? [], system.organizationNoticePolicies, organization, ['ISSO'])
    .emails[0] ?? '';

export function OrganizationStatusModal({
  system,
  users,
  services,
  initialOrganization = ''
}: {
  system: SystemRecord;
  users: UserRecord[];
  services: OrganizationServices;
  initialOrganization?: string;
}) {
  // In Progress users (accounts still being created through an open SAAR request) are never in a Status File.
  const shared = users.filter(user => !isInProgressUser(user)),
    organizations = Array.from(new Set(shared.map(user => user.organization).filter(Boolean))).sort((left, right) =>
      left.localeCompare(right)
    ),
    first = organizations.includes(initialOrganization) ? initialOrganization : (organizations[0] ?? ''),
    [organization, setOrganization] = useState(first),
    [issoEmail, setIssoEmail] = useState(() => issoFor(system, first)),
    [protect, setProtect] = useState(false),
    [passphrase, setPassphrase] = useState(''),
    [confirmation, setConfirmation] = useState(''),
    [busy, setBusy] = useState(false),
    [message, setMessage] = useState(''),
    organizationUsers = organizationStatusUsers(users, organization),
    activeCount = organizationUsers.filter(user => !user.disabled).length,
    disabledCount = organizationUsers.length - activeCount,
    inProgressCount = users.filter(user => user.organization === organization && isInProgressUser(user)).length;
  async function packageText() {
    const payload = organizationStatusPayload(system, users, organization);
    if (protect && passphrase !== confirmation) throw new Error('The passphrases do not match.');
    return JSON.stringify(
      protect
        ? await createEncryptedOrganizationStatusPackage(payload, passphrase)
        : await createOrganizationStatusPackage(payload),
      null,
      2
    );
  }
  function filename() {
    return organizationStatusFilename(system, organization);
  }
  function download(text: string) {
    const link = document.createElement('a'),
      url = URL.createObjectURL(new Blob([text], {type: 'application/json;charset=utf-8'}));
    link.href = url;
    link.download = filename();
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 0);
  }
  async function exportSnapshot() {
    setBusy(true);
    setMessage('');
    try {
      const text = await packageText();
      download(text);
      services.warnAudit(
        await services.audit(
          `EXPORT ORGANIZATION STATUS SNAPSHOT: organization ${organization}; ${organizationUsers.length} users including ${disabledCount} disabled; evidence files and shared paths excluded`,
          system.id
        )
      );
      setMessage(
        `${filename()} was downloaded with ${organizationUsers.length} users, including ${disabledCount} disabled.`
      );
    } catch (error) {
      setMessage(
        await services.report(
          'Organization Status File export failed.',
          error,
          system.id,
          'The Organization Status File could not be generated.'
        )
      );
    } finally {
      setBusy(false);
    }
  }
  async function emailSnapshot() {
    if (!validEmail(issoEmail.trim())) {
      setMessage('Enter a valid ISSO email address.');
      return;
    }
    if (!services.mapped(system.id)) {
      setMessage('Map the system folder before preparing the ISSO email so the export can be audited.');
      return;
    }
    const waits = copiesWait(system.id);
    if (waits) {
      setMessage(waits);
      return;
    }
    setBusy(true);
    setMessage('');
    try {
      const text = await packageText(),
        generatedAt = new Date().toISOString(),
        {subject, body} = organizationStatusEmail(
          system,
          organization,
          {total: organizationUsers.length, active: activeCount, disabled: disabledCount},
          generatedAt,
          protect
        ),
        action = `PREPARE ISSO STATUS SNAPSHOT: organization ${organization}; recipient ${issoEmail.trim()}; ${organizationUsers.length} users including ${disabledCount} disabled; protection ${protect ? 'AES-256-GCM' : 'integrity only'}; attachment ${filename()}`;
      if (!(await services.audit(action, system.id)))
        throw new Error('The audit record could not be written, so the email draft was not opened.');
      const operationId = await services.draft(system.id, {
        to: issoEmail.trim(),
        subject,
        body,
        attachmentFilename: filename(),
        attachmentText: text,
        auditSystemIds: [system.id]
      });
      if (operationId !== null)
        setMessage(
          `Opening the Outlook draft with the ${protect ? 'encrypted' : 'integrity-protected'} Organization Status File attached${operationId ? ` · Operation ${operationId}` : ''}. Review it before sending.`
        );
      else {
        download(text);
        window.location.assign(
          `mailto:${encodeURIComponent(issoEmail.trim())}?subject=${encodeURIComponent(subject)}&body=${encodeURIComponent(body)}`
        );
        setMessage(
          'The Organization Status File was downloaded and the email draft was opened. Attach the downloaded file before sending; browsers cannot attach files automatically.'
        );
      }
    } catch (error) {
      setMessage(
        await services.report(
          'ISSO Organization Status File email failed.',
          error,
          system.id,
          'The Organization Status File or Outlook draft could not be prepared.'
        )
      );
    } finally {
      setBusy(false);
    }
  }
  return (
    <>
      <p className="eyebrow">User Directory</p>
      <h2>Organization Status File</h2>
      <p className="hint">
        Makes a read-only file (.raptor-status.json) for one organization&apos;s ISSO, who opens it in R.A.P.T.O.R.
        without access to the system folder. It includes active and disabled users and leaves out In Progress users
        (accounts still being created through an open SAAR request), evidence files, file paths, audit logs, and every
        other organization. A SHA-256 check catches file damage; encrypt the file so the ISSO can also trust it was not
        edited. For a PDF report, use Compliance Snapshot (PDF) under Reports &amp; Oversight.
      </p>
      <div className="form-grid">
        <label>
          Organization
          <select
            value={organization}
            onChange={event => {
              setOrganization(event.target.value);
              setIssoEmail(issoFor(system, event.target.value));
            }}
          >
            {organizations.map(value => (
              <option key={value}>{value}</option>
            ))}
          </select>
        </label>
        <label>
          Organization ISSO Email
          <input
            type="email"
            maxLength={254}
            placeholder="isso@example.mil"
            value={issoEmail}
            onChange={event => setIssoEmail(event.target.value)}
          />
        </label>
      </div>
      <label className="checkbox">
        <input
          type="checkbox"
          checked={protect}
          onChange={event => {
            setProtect(event.target.checked);
            setMessage('');
          }}
        />
        Encrypt Organization Status File with a Passphrase
      </label>
      {protect && (
        <div className="form-grid">
          <label>
            Passphrase
            <input
              type="password"
              minLength={12}
              maxLength={1024}
              autoComplete="new-password"
              value={passphrase}
              onChange={event => setPassphrase(event.target.value)}
            />
          </label>
          <label>
            Confirm Passphrase
            <input
              type="password"
              minLength={12}
              maxLength={1024}
              autoComplete="new-password"
              value={confirmation}
              onChange={event => setConfirmation(event.target.value)}
            />
          </label>
          <p className="hint span2">
            Use at least 12 characters and provide the passphrase through a separate approved channel. It is never
            stored in R.A.P.T.O.R. or included in the email.
          </p>
        </div>
      )}
      <div className="audit-summary">
        <span>
          <b>{organizationUsers.length}</b>Total Users
        </span>
        <span>
          <b>{activeCount}</b>Active
        </span>
        <span>
          <b>{disabledCount}</b>Disabled
        </span>
      </div>
      {inProgressCount > 0 && (
        <p className="hint">
          {inProgressCount} In Progress user{inProgressCount === 1 ? ' is' : 's are'} left out of this file and these
          counts.
        </p>
      )}
      <div className="message-actions">
        <button
          disabled={
            busy || !organizationUsers.length || (protect && (passphrase.length < 12 || passphrase !== confirmation))
          }
          onClick={() => void exportSnapshot()}
        >
          {busy ? 'Preparing…' : 'Download Status File'}
        </button>
        <button
          className="primary"
          disabled={
            busy ||
            !organizationUsers.length ||
            !validEmail(issoEmail.trim()) ||
            (protect && (passphrase.length < 12 || passphrase !== confirmation))
          }
          onClick={() => void emailSnapshot()}
        >
          {busy ? 'Preparing…' : 'Open Outlook Email to ISSO'}
        </button>
      </div>
      <StatusLine message={message} />
    </>
  );
}
