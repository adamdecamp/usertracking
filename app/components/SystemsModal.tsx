'use client';

import {useRef, useState} from 'react';
import {useMarkSaved} from './AccessibleModal';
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
  system?: SystemRecord;
  setSystems: (x: SystemRecord[]) => void;
  folderName?: string;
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
    [message, setMessage] = useState(''),
    markSaved = useMarkSaved(),
    addRef = useRef<HTMLDivElement>(null),
    editRef = useRef<HTMLDivElement>(null);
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
      setMessage(
        changed === false ? `${oneLine(editName)} has no changes to save.` : `${oneLine(editName)} was updated.`
      );
    } catch (error) {
      setMessage(
        (
          await reportOperationalError('Information system update failed.', error, current.id, {
            fallback: 'The information system could not be updated.'
          })
        ).message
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
        <p className="eyebrow">Administration</p>
        <h2>Set Up Your Information System</h2>
        <p className="hint">
          R.A.P.T.O.R. tracks one information system. Enter it once, then map its system folder. To open a system that
          already has a system folder, close this window and choose <b>Map System Folder</b> instead.
        </p>
        <div className="form-grid add-system" ref={addRef}>
          <input
            maxLength={200}
            placeholder="System Name"
            aria-label="System Name"
            value={name}
            onChange={e => setName(e.target.value)}
          />
          <input
            maxLength={200}
            placeholder="System Type"
            aria-label="System Type"
            value={type}
            onChange={e => setType(e.target.value)}
          />
          <input
            maxLength={200}
            placeholder="Organization"
            aria-label="System Organization"
            value={org}
            onChange={e => setOrg(e.target.value)}
          />
          <button className="primary" disabled={!oneLine(name) || !oneLine(type)} onClick={setUp}>
            Set Up System
          </button>
        </div>
        {message && (
          <p className="renamer-message" aria-live="polite">
            {message}
          </p>
        )}
      </>
    );
  return (
    <>
      <p className="eyebrow">Administration</p>
      <h2>Edit System</h2>
      <p className="hint">
        R.A.P.T.O.R. tracks one information system. Change its name, type, organization, or time zone here, or map its
        system folder again if the folder moved. To work on a different system, choose{' '}
        <b>Use a Different System Folder</b>; it replaces this one on this computer.
      </p>
      {message && (
        <p className="renamer-message" aria-live="polite">
          {message}
        </p>
      )}
      <div className="system-list">
        <div>
          {editing ? (
            <div className="form-grid system-edit" ref={editRef}>
              <label>
                System Name
                <input required maxLength={200} value={editName} onChange={event => setEditName(event.target.value)} />
              </label>
              <label>
                System Type
                <input required maxLength={200} value={editType} onChange={event => setEditType(event.target.value)} />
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
                  disabled={busy}
                  onClick={() => {
                    markSaved(editRef.current);
                    setEditing(false);
                  }}
                >
                  Cancel
                </button>
                <button
                  className="primary"
                  disabled={busy || !oneLine(editName) || !oneLine(editType)}
                  onClick={() => void saveEdit(system)}
                >
                  {busy ? 'Saving…' : 'Save Changes'}
                </button>
              </div>
            </div>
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
                <button disabled={busy} onClick={() => beginEdit(system)}>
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
