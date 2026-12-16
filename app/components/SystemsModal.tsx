'use client';

import {useEffect, useRef, useState} from 'react';
import {useMarkSaved} from './AccessibleModal';
import {DialogMessage, useDialogMessage} from './DialogMessage';
import {oneLineText as oneLine} from '../error-utils';
import type {SystemRecord} from '../domain/tracker-models';
import {timeZoneLabel} from '../compliance-time-zone';
import {TimeZoneSelect} from './TimeZonePrompt';
import {appendAudit, reportOperationalError} from '../storage-session';
import {warnAuditFailure} from '../system-storage';
import {uid} from '../page-helpers';

/**
 * R.A.P.T.O.R. is purpose-made for one information system. This window sets that system up the first time and edits its
 * name, type, organization, and time zone afterward; there is no second system to add, switch to, archive, or delete.
 */
export function SystemsModal({
  system,
  setSystems,
  folderName,
  onMap,
  onReplace,
  onEdit
}: {
  system?: SystemRecord | undefined;
  setSystems: (x: SystemRecord[]) => void;
  folderName?: string | undefined;
  onMap: (systemId: string) => void;
  onReplace: (systemId: string) => void;
  onEdit: (system: SystemRecord) => Promise<boolean | void>;
}) {
  const [name, setName] = useState(''),
    [type, setType] = useState(''),
    [org, setOrg] = useState(''),
    [editing, setEditing] = useState(false),
    [editName, setEditName] = useState(''),
    [editType, setEditType] = useState(''),
    [editOrg, setEditOrg] = useState(''),
    [editTimeZone, setEditTimeZone] = useState(''),
    [busy, setBusy] = useState(false),
    [message, setMessage] = useDialogMessage(),
    markSaved = useMarkSaved(),
    addRef = useRef<HTMLFormElement>(null),
    editRef = useRef<HTMLFormElement>(null),
    editButton = useRef<HTMLButtonElement>(null),
    focusAfterEdit = useRef(false);
  // Opening the edit form puts the keyboard in its first field; closing it hands the keyboard back to Edit.
  useEffect(() => {
    if (editing) {
      const first = editRef.current?.querySelector<HTMLInputElement>('input');
      first?.focus();
      first?.scrollIntoView?.({block: 'nearest'});
    } else if (focusAfterEdit.current) editButton.current?.focus();
    focusAfterEdit.current = false;
  }, [editing]);
  function beginEdit(current: SystemRecord) {
    setEditing(true);
    setEditName(current.name);
    setEditType(current.type);
    setEditOrg(current.organization);
    setEditTimeZone(current.timeZone ?? '');
    setMessage('');
  }
  async function saveEdit(current: SystemRecord) {
    setBusy(true);
    setMessage('');
    try {
      const changed = await onEdit({
        ...current,
        name: editName,
        type: editType,
        organization: editOrg,
        timeZone: editTimeZone || undefined
      });
      markSaved(editRef.current);
      setEditing(false);
      focusAfterEdit.current = true;
      setMessage(
        changed === false ? `${oneLine(editName)} has no changes to save.` : `${oneLine(editName)} was updated.`
      );
    } catch (error) {
      setMessage(
        (
          await reportOperationalError('Information system update failed.', error, current.id, {
            fallback: 'The information system could not be updated.'
          })
        ).message,
        'error'
      );
    } finally {
      setBusy(false);
    }
  }
  function setUp() {
    const cleanName = oneLine(name),
      cleanType = oneLine(type),
      cleanOrg = oneLine(org);
    if (!cleanName || !cleanType) return;
    const id = uid();
    setSystems([{id, name: cleanName, type: cleanType, organization: cleanOrg, archived: false}]);
    void appendAudit(
      `SET UP SYSTEM: ${cleanName}; type ${cleanType}; organization ${cleanOrg || 'not specified'}`,
      id
    ).then(warnAuditFailure);
    markSaved(addRef.current);
    setName('');
    setType('');
    setOrg('');
    setMessage(`${cleanName} was set up. Map its system folder next.`);
  }
  if (!system)
    return (
      <>
        <p className="eyebrow">User Administration</p>
        <h2>Set Up Your Information System</h2>
        <p className="hint">
          R.A.P.T.O.R. tracks one information system. Enter it once, then map its system folder. To open a system that
          already has a system folder, close this window and choose <b>Map System Folder</b> instead.
        </p>
        <form
          noValidate
          className="form-grid add-system"
          ref={addRef}
          onSubmit={event => {
            event.preventDefault();
            setUp();
          }}
        >
          <label>
            <span>
              System Name<span className="required-marker">(required)</span>
            </span>
            <input maxLength={200} aria-required="true" value={name} onChange={e => setName(e.target.value)} />
          </label>
          <label>
            <span>
              System Type<span className="required-marker">(required)</span>
            </span>
            <input maxLength={200} aria-required="true" value={type} onChange={e => setType(e.target.value)} />
          </label>
          <label>
            Organization
            <input maxLength={200} value={org} onChange={e => setOrg(e.target.value)} />
          </label>
          <button type="submit" className="primary" disabled={!oneLine(name) || !oneLine(type)}>
            Set Up System
          </button>
        </form>
        <DialogMessage message={message} />
      </>
    );
  return (
    <>
      <p className="eyebrow">User Administration</p>
      <h2>Edit System</h2>
      <p className="hint">
        R.A.P.T.O.R. tracks one information system. Change its name, type, organization, or time zone here, or map its
        system folder again if the folder moved. To work on a different system, choose{' '}
        <b>Use a Different System Folder</b>; it replaces this one on this computer.
      </p>
      <DialogMessage message={message} />
      <div className="system-list">
        <div>
          {editing ? (
            <form
              noValidate
              className="form-grid system-edit"
              ref={editRef}
              onSubmit={event => {
                event.preventDefault();
                if (!busy && oneLine(editName) && oneLine(editType)) void saveEdit(system);
              }}
            >
              <label>
                <span>
                  System Name<span className="required-marker">(required)</span>
                </span>
                <input
                  required
                  aria-required="true"
                  maxLength={200}
                  value={editName}
                  onChange={event => setEditName(event.target.value)}
                />
              </label>
              <label>
                <span>
                  System Type<span className="required-marker">(required)</span>
                </span>
                <input
                  required
                  aria-required="true"
                  maxLength={200}
                  value={editType}
                  onChange={event => setEditType(event.target.value)}
                />
              </label>
              <label>
                Organization
                <input maxLength={200} value={editOrg} onChange={event => setEditOrg(event.target.value)} />
              </label>
              <label className="system-time-zone">
                Time Zone (decides Due and Overdue dates)
                <TimeZoneSelect
                  value={editTimeZone}
                  onChange={setEditTimeZone}
                  unsetLabel={system.timeZone ? undefined : 'Not Set (using each computer’s time zone)'}
                />
              </label>
              <div className="system-actions">
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => {
                    focusAfterEdit.current = true;
                    markSaved(editRef.current);
                    setEditing(false);
                  }}
                >
                  Cancel
                </button>
                <button type="submit" className="primary" disabled={busy || !oneLine(editName) || !oneLine(editType)}>
                  {busy ? 'Saving…' : 'Save Changes'}
                </button>
              </div>
            </form>
          ) : (
            <>
              <div>
                <strong>{system.name}</strong>
                <small>
                  {system.type} · {system.organization || 'No Organization'}
                  <br />
                  Time Zone: {system.timeZone ? timeZoneLabel(system.timeZone) : 'Not Set (using this computer)'}
                  <br />
                  Folder: {folderName ?? 'Not Mapped on This Computer'}
                </small>
              </div>
              <div className="system-actions">
                <button disabled={busy} onClick={() => onMap(system.id)}>
                  Map System Folder
                </button>
                <button ref={editButton} disabled={busy} onClick={() => beginEdit(system)}>
                  Edit
                </button>
                <button disabled={busy} onClick={() => onReplace(system.id)}>
                  Use a Different System Folder
                </button>
              </div>
            </>
          )}
        </div>
      </div>
    </>
  );
}
