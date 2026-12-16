'use client';

import {useRef, useState, type DragEvent} from 'react';
import {acceptsEvidenceExtension} from '../evidence-validation';
import {notify} from './NotificationCenter';

const evidenceAccept = '.pdf,.zip,application/pdf,application/zip,application/x-zip-compressed';

/** Accepts a chosen or dropped evidence file if it is a PDF or ZIP, and says why not otherwise. */
export function selectEvidenceFile(kind: string, file: File | undefined, onFile: (file: File) => void | Promise<void>) {
  if (!file) return;
  if (!acceptsEvidenceExtension(file.name)) {
    notify(`${kind}: select a PDF or a ZIP containing exactly one PDF.`, 'warning', 'Unsupported Evidence File');
    return;
  }
  void onFile(file);
}

/** What happens to a chosen file: the name it will be stored under, or why no name can be made. */
export function EvidenceSelectionNotes({
  file,
  canonicalName,
  nameWarning
}: {
  file?: File | null | undefined;
  canonicalName?: string | undefined;
  nameWarning?: string | undefined;
}) {
  return (
    <>
      {canonicalName && (
        <small>
          Document Renamer validated this upload. It will be stored as{' '}
          <span className="file-name">{canonicalName}</span>.
        </small>
      )}
      {file && canonicalName === undefined && (
        <small>
          A file name cannot be built from the details entered. Check the name, organization, and Access Roles.
        </small>
      )}
      {nameWarning && (
        <small className="evidence-name-warning" role="alert">
          {nameWarning}
        </small>
      )}
    </>
  );
}

export function EvidenceFilePicker({
  kind,
  file,
  onFile,
  disabled = false,
  required = true,
  canonicalName,
  nameWarning,
  compact = false
}: {
  kind: string;
  file?: File | null | undefined;
  onFile: (file: File) => void | Promise<void>;
  disabled?: boolean | undefined;
  required?: boolean | undefined;
  canonicalName?: string | undefined;
  /** Shown when the stored name differs from what the chosen file says about itself. */ nameWarning?:
    string | undefined;
  /** Just a Choose File button, for a table row that shows the notes and takes dropped files itself. */
  compact?: boolean | undefined;
}) {
  const input = useRef<HTMLInputElement>(null),
    [dragging, setDragging] = useState(false);
  function select(fileToSelect?: File) {
    if (disabled) return;
    selectEvidenceFile(kind, fileToSelect, onFile);
  }
  function drop(event: DragEvent<HTMLDivElement>) {
    event.preventDefault();
    setDragging(false);
    select(event.dataTransfer.files?.[0]);
  }
  // Read-only and archived records cannot take uploads, so show no upload box at all.
  if (disabled) return null;
  const chooser = (
    <>
      <button
        type="button"
        disabled={disabled}
        aria-label={compact ? `${file ? 'Replace' : 'Choose'} ${kind} File` : undefined}
        onClick={() => input.current?.click()}
      >
        {compact ? (file ? 'Replace File' : 'Choose File') : file ? 'Replace File' : 'Browse Files'}
      </button>
      <input
        ref={input}
        hidden
        type="file"
        accept={evidenceAccept}
        disabled={disabled}
        onChange={event => {
          select(event.target.files?.[0]);
          event.currentTarget.value = '';
        }}
      />
    </>
  );
  if (compact) return chooser;
  return (
    <div
      className={`evidence-picker${dragging ? ' dragging' : ''}${disabled ? ' disabled' : ''}`}
      role="group"
      aria-label={`${kind} Upload`}
      onDragEnter={event => {
        event.preventDefault();
        if (!disabled) setDragging(true);
      }}
      onDragOver={event => {
        event.preventDefault();
        if (!disabled) {
          event.dataTransfer.dropEffect = 'copy';
          setDragging(true);
        }
      }}
      onDragLeave={event => {
        if (!event.currentTarget.contains(event.relatedTarget as Node)) setDragging(false);
      }}
      onDrop={drop}
    >
      <div className="evidence-picker-head">
        <strong>{kind}</strong>
        {(file || required) && <b>{file ? 'Ready' : 'Required'}</b>}
      </div>
      <p>
        {file?.name || 'Drag and drop a PDF or one-PDF ZIP here, or browse with File Explorer.'}
        <EvidenceSelectionNotes file={file} canonicalName={canonicalName} nameWarning={nameWarning} />
      </p>
      {chooser}
    </div>
  );
}
