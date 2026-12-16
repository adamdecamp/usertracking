'use client';

import {useEffect, useRef, useState} from 'react';
import {useMarkSaved} from './AccessibleModal';
import {
  contactLimits,
  contactMethodProblem,
  contactPositionChoices,
  normalizeContact,
  sameContact,
  sortContacts,
  type ContactMethod,
  type ContactMethodType,
  type OrganizationContact
} from '../domain/organization-contacts';

const otherPosition = '__other__';
type Draft = {
  id: string;
  organization: string;
  position: string;
  customPosition: string;
  name: string;
  methods: ContactMethod[];
};

const placeholder = (type: ContactMethodType) => (type === 'Email' ? 'name@example.mil' : '(555) 555-0100 x123');

/** Program Manager, CPSO/FSO/GSSO, ISSM, ISSO, System Administrator, and custom positions for each organization. */
export function OrganizationContacts({
  organizations,
  contacts,
  onSave,
  readOnly = false
}: {
  organizations: readonly string[];
  contacts: readonly OrganizationContact[];
  onSave: (contacts: OrganizationContact[]) => Promise<void>;
  readOnly?: boolean;
}) {
  const [draft, setDraft] = useState<Draft>(),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [status, setStatus] = useState(''),
    [filter, setFilter] = useState('all'),
    // The contact just removed, offered back until the next contact change or until the window closes.
    [removed, setRemoved] = useState<OrganizationContact>(),
    markSaved = useMarkSaved(),
    formRef = useRef<HTMLFormElement>(null),
    undoRef = useRef<HTMLButtonElement>(null),
    statusRef = useRef<HTMLParagraphElement>(null),
    opener = useRef<HTMLElement | null>(null),
    draftOpen = !!draft,
    draftWasOpen = useRef(false);
  // The Remove button is gone once its row is, so keyboard focus moves to Undo.
  useEffect(() => {
    if (removed) undoRef.current?.focus();
  }, [removed]);
  // Opening the contact form puts the keyboard in its first field; closing it hands the keyboard back to the button
  // that opened it (Add Contact or the row's Edit), or to the status line when that button is gone.
  useEffect(() => {
    if (draftOpen) {
      const first = formRef.current?.querySelector<HTMLElement>('select, input');
      first?.focus();
      formRef.current?.scrollIntoView?.({block: 'nearest'});
    } else if (draftWasOpen.current) (opener.current?.isConnected ? opener.current : statusRef.current)?.focus();
    draftWasOpen.current = draftOpen;
  }, [draftOpen]);
  const rememberOpener = () => {
    opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  };
  const choices = contactPositionChoices(contacts),
    allOrganizations = Array.from(new Set([...organizations, ...contacts.map(contact => contact.organization)])).sort(
      (left, right) => left.localeCompare(right)
    );
  const shown = sortContacts(contacts.filter(contact => filter === 'all' || contact.organization === filter)),
    groups = Array.from(new Set(shown.map(contact => contact.organization)));
  // A saved change ends any Undo offer; a failed save leaves it in place.
  const save = async (next: OrganizationContact[], done: string) => {
    setBusy(true);
    setError('');
    try {
      await onSave(sortContacts(next));
      markSaved(formRef.current);
      setRemoved(undefined);
      setDraft(undefined);
      setStatus(done);
      return true;
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The contacts could not be saved.');
      return false;
    } finally {
      setBusy(false);
    }
  };
  const startAdd = () => {
    rememberOpener();
    setError('');
    setStatus('');
    setRemoved(undefined);
    const onlyOrganization = allOrganizations.length === 1 ? allOrganizations[0] : undefined;
    setDraft({
      id: crypto.randomUUID(),
      organization: filter !== 'all' ? filter : (onlyOrganization ?? ''),
      position: '',
      customPosition: '',
      name: '',
      methods: [{type: 'Email', value: ''}]
    });
  };
  const startEdit = (contact: OrganizationContact) => {
    rememberOpener();
    setError('');
    setStatus('');
    setRemoved(undefined);
    setDraft({
      id: contact.id,
      organization: contact.organization,
      position: choices.includes(contact.position) ? contact.position : otherPosition,
      customPosition: choices.includes(contact.position) ? '' : contact.position,
      name: contact.name,
      methods: contact.methods.map(method => ({...method}))
    });
  };
  const submit = () => {
    if (!draft) return;
    try {
      const contact = normalizeContact(
        {
          id: draft.id,
          organization: draft.organization,
          position: draft.position === otherPosition ? draft.customPosition : draft.position,
          name: draft.name,
          methods: draft.methods
        },
        allOrganizations,
        choices
      );
      const existing = contacts.find(item => item.id === contact.id),
        exists = !!existing;
      if (existing && sameContact(existing, contact)) {
        markSaved(formRef.current);
        setDraft(undefined);
        setError('');
        setStatus(`No changes to save for ${contact.position} ${contact.name}.`);
        return;
      }
      void save(
        exists ? contacts.map(item => (item.id === contact.id ? contact : item)) : [...contacts, contact],
        `${exists ? 'Updated' : 'Added'} ${contact.position} ${contact.name} for ${contact.organization}.`
      );
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The contact is incomplete.');
    }
  };
  // Removal is saved and audited at once; Undo puts the same contact back (audited as added) instead of asking first.
  const remove = async (contact: OrganizationContact) => {
    if (
      await save(
        contacts.filter(item => item.id !== contact.id),
        `Removed ${contact.position} ${contact.name} from ${contact.organization}.`
      )
    )
      setRemoved(contact);
  };
  // The Undo button leaves once the contact is back, so focus moves to the status line that says so.
  const undoRemove = async () => {
    if (!removed || contacts.some(item => item.id === removed.id)) return;
    if (await save([...contacts, removed], `Restored ${removed.position} ${removed.name} to ${removed.organization}.`))
      statusRef.current?.focus();
  };
  const update = (change: Partial<Draft>) => setDraft(current => current && {...current, ...change});
  const updateMethod = (index: number, change: Partial<ContactMethod>) =>
    setDraft(
      current =>
        current && {
          ...current,
          methods: current.methods.map((method, position) => (position === index ? {...method, ...change} : method))
        }
    );
  return (
    <section className="organization-contacts" aria-label="Organization Contacts">
      <h3>Organization Contacts</h3>
      {readOnly ? (
        <p className="hint">
          Contacts can be viewed but not changed without active Full Access. Select an email address or phone number to
          contact that person.
        </p>
      ) : (
        <p className="hint">
          Record who to contact for each organization. Choose a standard position or <b>Other</b> to create your own;
          custom positions are offered for every organization in this system. Changes are saved to the local copy,
          audited, and included in the next Commit.
        </p>
      )}
      <div className="directory-actions">
        <label className="organization-contacts-filter">
          Organization
          <select
            aria-label="Filter Contacts by Organization"
            data-ignore-unsaved
            value={filter}
            onChange={event => setFilter(event.target.value)}
          >
            <option value="all">All Organizations</option>
            {allOrganizations.map(value => (
              <option key={value}>{value}</option>
            ))}
          </select>
        </label>
        {!readOnly && (
          <button
            type="button"
            className="primary"
            disabled={busy || !!draft || !allOrganizations.length || contacts.length >= contactLimits.perSystem}
            onClick={startAdd}
          >
            Add Contact
          </button>
        )}
      </div>
      {!readOnly && !allOrganizations.length && (
        <p className="hint">Create an organization before adding its contacts.</p>
      )}
      {draft && (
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
                Organization<span className="required-marker">(required)</span>
              </span>
              <select
                aria-label="Contact Organization"
                aria-required="true"
                value={draft.organization}
                onChange={event => update({organization: event.target.value})}
              >
                <option value="">Choose…</option>
                {allOrganizations.map(value => (
                  <option key={value}>{value}</option>
                ))}
              </select>
            </label>
            <label>
              <span>
                Position<span className="required-marker">(required)</span>
              </span>
              <select
                aria-label="Position"
                aria-required="true"
                value={draft.position}
                onChange={event => update({position: event.target.value})}
              >
                <option value="">Choose…</option>
                {choices.map(value => (
                  <option key={value}>{value}</option>
                ))}
                <option value={otherPosition}>Other…</option>
              </select>
            </label>
            {draft.position === otherPosition && (
              <label>
                <span>
                  New Position<span className="required-marker">(required)</span>
                </span>
                <input
                  aria-label="New Position"
                  aria-required="true"
                  value={draft.customPosition}
                  maxLength={contactLimits.position}
                  placeholder="Security Officer"
                  onChange={event => update({customPosition: event.target.value})}
                />
              </label>
            )}
            <label>
              <span>
                Name<span className="required-marker">(required)</span>
              </span>
              <input
                aria-label="Contact Name"
                aria-required="true"
                value={draft.name}
                maxLength={contactLimits.name}
                onChange={event => update({name: event.target.value})}
              />
            </label>
          </div>
          {draft.methods.map((method, index) => {
            const problem = method.value.trim() ? contactMethodProblem(method) : undefined;
            return (
              <div className="form-grid organization-contact-method" key={index}>
                <label>
                  <span>Contact By</span>
                  <select
                    aria-label={`Contact Method ${index + 1}`}
                    value={method.type}
                    onChange={event => updateMethod(index, {type: event.target.value as ContactMethodType, value: ''})}
                  >
                    <option>Email</option>
                    <option>Phone</option>
                  </select>
                </label>
                <label>
                  <span>{method.type === 'Email' ? 'Email Address' : 'Phone Number'}</span>
                  <input
                    aria-label={`${method.type === 'Email' ? 'Email Address' : 'Phone Number'} ${index + 1}`}
                    type={method.type === 'Email' ? 'email' : 'tel'}
                    value={method.value}
                    maxLength={method.type === 'Email' ? contactLimits.email : contactLimits.phone}
                    placeholder={placeholder(method.type)}
                    onChange={event => updateMethod(index, {value: event.target.value})}
                  />
                  {problem && <small className="restore-warning">{problem}</small>}
                </label>
                {draft.methods.length > 1 && (
                  <button
                    type="button"
                    onClick={() => update({methods: draft.methods.filter((_, position) => position !== index)})}
                  >
                    Remove
                  </button>
                )}
              </div>
            );
          })}
          <div className="directory-actions">
            <button
              type="button"
              disabled={draft.methods.length >= contactLimits.methods}
              onClick={() =>
                update({
                  methods: [
                    ...draft.methods,
                    {type: draft.methods.some(method => method.type === 'Email') ? 'Phone' : 'Email', value: ''}
                  ]
                })
              }
            >
              Add Email or Phone
            </button>
            <button
              type="button"
              disabled={busy}
              onClick={() => {
                markSaved(formRef.current);
                setDraft(undefined);
                setError('');
              }}
            >
              Cancel
            </button>
            <button type="submit" className="primary" disabled={busy}>
              {busy ? 'Saving…' : 'Save Contact'}
            </button>
          </div>
        </form>
      )}
      {/* Always on the page, empty until there is news, so a screen reader hears the line when it is filled. */}
      <p className="dialog-message ok" role="status" ref={statusRef} tabIndex={-1}>
        {status}
        {status && removed && !readOnly && (
          <>
            {' '}
            <button type="button" ref={undoRef} disabled={busy} onClick={() => void undoRemove()}>
              Undo
            </button>
          </>
        )}
      </p>
      {error && (
        <p className="dialog-message error" role="alert">
          {error}
        </p>
      )}
      {groups.map(organization => (
        <div key={organization} className="organization-contact-group">
          <h4>{organization}</h4>
          <div className="system-list">
            {shown
              .filter(contact => contact.organization === organization)
              .map(contact => (
                <div key={contact.id}>
                  <div>
                    <strong>{contact.position}</strong>
                    <small>{contact.name}</small>
                    <small>
                      {contact.methods.map((method, index) => (
                        <span key={index}>
                          {index > 0 ? ' · ' : ''}
                          <a
                            href={
                              method.type === 'Email'
                                ? `mailto:${method.value}`
                                : `tel:${method.value.replace(/[^0-9+]/g, '')}`
                            }
                          >
                            {method.value}
                          </a>
                        </span>
                      ))}
                    </small>
                  </div>
                  {!readOnly && (
                    <div className="directory-actions">
                      <button type="button" disabled={busy || !!draft} onClick={() => startEdit(contact)}>
                        Edit
                      </button>
                      <button type="button" disabled={busy || !!draft} onClick={() => void remove(contact)}>
                        Remove
                      </button>
                    </div>
                  )}
                </div>
              ))}
          </div>
        </div>
      ))}
      {!contacts.length && (readOnly || allOrganizations.length > 0) && (
        <div className="empty">No contacts have been added yet.</div>
      )}
    </section>
  );
}
