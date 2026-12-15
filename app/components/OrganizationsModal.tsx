'use client';

import {useEffect, useRef, useState} from 'react';
import type {SystemRecord, UserRecord} from '../domain/tracker-models';
import type {OrganizationContact} from '../domain/organization-contacts';
import {validOrganizationFolderName} from '../document-renamer-utils';
import {oneLineText as oneLine} from '../error-utils';
import {OrganizationContacts} from './OrganizationContacts';
import {OrganizationNoticePolicies} from './OrganizationNoticePolicies';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {useMarkSaved} from './AccessibleModal';
import type {OrganizationServices} from './organization-services';
import {DialogMessage, useDialogMessage} from './DialogMessage';

const byName = (left: string, right: string) => left.localeCompare(right);

/** Organization folders and contacts are read once, from storage when mapped and from user records otherwise. */
function useOrganizationNames(system: SystemRecord, users: UserRecord[], services: OrganizationServices) {
  const [organizations, setOrganizations] = useState<string[]>([]),
    [loading, setLoading] = useState(true),
    [message, setMessage] = useDialogMessage();
  useEffect(() => {
    let active = true;
    const recorded = users.map(user => user.organization);
    void services
      .listOrganizations(system.id, recorded)
      .then(folders => {
        if (active)
          setOrganizations(
            Array.from(new Set([...folders, ...recorded.filter(validOrganizationFolderName)])).sort(byName)
          );
      })
      .catch(async error => {
        const reported = await services.report(
          'Organization folder listing failed.',
          error,
          system.id,
          'The Organizations folder could not be read.'
        );
        if (active) {
          setOrganizations(Array.from(new Set(recorded.filter(validOrganizationFolderName))).sort(byName));
          setMessage(reported, 'error');
        }
      })
      .finally(() => {
        if (active) setLoading(false);
      });
    return () => {
      active = false;
    };
  }, [services, setMessage, system.id, users]);
  return {organizations, setOrganizations, loading, message, setMessage};
}

function OrganizationsModal({
  system,
  users,
  services,
  onContacts,
  onNoticePolicies
}: {
  system: SystemRecord;
  users: UserRecord[];
  services: OrganizationServices;
  onContacts: (contacts: OrganizationContact[]) => Promise<void>;
  onNoticePolicies: (policies: OrganizationNoticePolicy[]) => Promise<void>;
}) {
  const {organizations, setOrganizations, loading, message, setMessage} = useOrganizationNames(system, users, services),
    [name, setName] = useState(''),
    [saving, setSaving] = useState(false),
    markSaved = useMarkSaved(),
    addRef = useRef<HTMLFormElement>(null),
    creating = useRef(false);
  async function create() {
    if (creating.current) return;
    const requested = oneLine(name);
    if (!validOrganizationFolderName(requested)) {
      setMessage(
        'Enter a valid organization name. Document types such as SAAR are reserved and cannot be organizations.',
        'error'
      );
      return;
    }
    const existing = organizations.find(value => value.toUpperCase() === requested.toUpperCase());
    if (existing) {
      setMessage(`${existing} already exists in the Organizations folder.`, 'error');
      return;
    }
    creating.current = true;
    setSaving(true);
    setMessage('');
    try {
      const created = await services.createOrganization(system.id, requested);
      setOrganizations(current => (current.includes(created) ? current : [...current, created].sort(byName)));
      markSaved(addRef.current);
      setName('');
      setMessage(`${created} was created at Organizations/${created}.`);
      services.warnAudit(await services.audit(`CREATE ORGANIZATION FOLDER: Organizations/${created}`, system.id));
    } catch (error) {
      setMessage(
        await services.report(
          'Organization folder creation failed.',
          error,
          system.id,
          'The organization folder could not be created.'
        ),
        'error'
      );
    } finally {
      creating.current = false;
      setSaving(false);
    }
  }
  return (
    <>
      <p className="eyebrow">User Administration</p>
      <h2>Manage Organizations</h2>
      <p className="hint">
        Each organization is a folder under <b>Organizations</b> in the system folder. Document folders such as SAAR go
        inside an organization folder and are never treated as organizations.
      </p>
      <form
        noValidate
        className="form-grid add-system"
        ref={addRef}
        onSubmit={event => {
          event.preventDefault();
          void create();
        }}
      >
        <label>
          <span>
            New Organization Name<span className="required-marker">(required)</span>
          </span>
          <input
            maxLength={80}
            aria-label="New Organization Name"
            aria-required="true"
            value={name}
            onChange={event => setName(event.target.value)}
          />
        </label>
        <button type="submit" className="primary" disabled={saving || !name.trim()}>
          {saving ? 'Creating…' : 'Create Organization'}
        </button>
      </form>
      <DialogMessage message={message} />
      <div className="system-list">
        {organizations.map(organization => (
          <div key={organization}>
            <div>
              <strong>{organization}</strong>
              <small>Organizations/{organization}</small>
            </div>
          </div>
        ))}
        {loading && <div className="empty">Reading Organization Folders…</div>}
        {!loading && !organizations.length && (
          <div className="empty">No organizations have been created for this system.</div>
        )}
      </div>
      {!loading && (
        <>
          <OrganizationContacts
            organizations={organizations}
            contacts={system.organizationContacts ?? []}
            onSave={onContacts}
          />
          <OrganizationNoticePolicies
            organizations={organizations}
            policies={system.organizationNoticePolicies ?? []}
            onSave={onNoticePolicies}
          />
        </>
      )}
    </>
  );
}

type ModalProps = {
  system: SystemRecord;
  users: UserRecord[];
  services: OrganizationServices;
  canWrite: boolean;
  manage: boolean;
  onContacts: (contacts: OrganizationContact[]) => Promise<void>;
  onNoticePolicies: (policies: OrganizationNoticePolicy[]) => Promise<void>;
};

/**
 * Manage Organizations (folders and contacts) when `manage` is set; otherwise
 * Organization Contacts on their own, opened directly from the User Directory,
 * which read-only sessions can view and use.
 */
export function OrganizationContactsModal({manage, canWrite, ...props}: ModalProps) {
  return manage && canWrite ? <OrganizationsModal {...props} /> : <ContactsOnly {...props} canWrite={canWrite} />;
}

function ContactsOnly({system, users, services, canWrite, onContacts, onNoticePolicies}: Omit<ModalProps, 'manage'>) {
  const {organizations, loading, message} = useOrganizationNames(system, users, services);
  return (
    <>
      <p className="eyebrow">User Administration</p>
      <h2>Organization Contacts</h2>
      <DialogMessage message={message} />
      {loading ? (
        <div className="empty">Reading Organizations…</div>
      ) : (
        <>
          <OrganizationContacts
            organizations={organizations}
            contacts={system.organizationContacts ?? []}
            onSave={onContacts}
            readOnly={!canWrite}
          />
          <OrganizationNoticePolicies
            organizations={organizations}
            policies={system.organizationNoticePolicies ?? []}
            onSave={onNoticePolicies}
            readOnly={!canWrite}
          />
        </>
      )}
    </>
  );
}
