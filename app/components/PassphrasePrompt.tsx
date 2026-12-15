'use client';

import {useId, useRef, useState} from 'react';
import {AccessibleModal} from './AccessibleModal';

/**
 * Asks for the passphrase of an encrypted Organization Status File. The passphrase is masked as it is typed. A
 * passphrase that does not open the file keeps the window open so it can be typed again; any other reason the file
 * cannot be opened is shown as it is. Cancel opens nothing.
 */
export function PassphrasePrompt({
  onSubmit,
  onCancel
}: {
  /** Tries the passphrase: true when the file opened, false when the passphrase did not open it, else the reason. */
  onSubmit: (passphrase: string) => Promise<boolean | string>;
  onCancel: () => void;
}) {
  const [passphrase, setPassphrase] = useState(''),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    input = useRef<HTMLInputElement>(null),
    inputId = useId(),
    errorId = useId();
  // Not closeDisabled={busy}: changing it would make the window record the field, not the opener, as where focus goes
  // back to. While the file is being opened, Escape and × do nothing instead.
  return (
    <AccessibleModal
      label="Enter Passphrase"
      onClose={() => {
        if (!busy) onCancel();
      }}
      backdropClassName="passphrase-backdrop"
      contentClassName="confirmation-dialog"
    >
      <form
        noValidate
        onSubmit={async event => {
          event.preventDefault();
          if (busy || !passphrase) return;
          setBusy(true);
          setError('');
          const result = await onSubmit(passphrase);
          if (result === true) return;
          setBusy(false);
          setError(result || 'This file could not be opened with that passphrase. Check it and try again.');
          // The button pressed was disabled while the file was opened, so the keyboard goes back to the field.
          input.current?.focus();
          input.current?.select();
        }}
      >
        <p className="eyebrow">Organization Status File</p>
        <h2>Enter Passphrase</h2>
        <p>This Organization Status File is encrypted. Enter the passphrase that was provided separately.</p>
        <label className="passphrase-field" htmlFor={inputId}>
          Passphrase
        </label>
        {/* A passphrase is not an entry to keep, so closing never asks about unsaved changes because of it. */}
        <input
          ref={input}
          id={inputId}
          type="password"
          autoComplete="off"
          data-ignore-unsaved
          readOnly={busy}
          value={passphrase}
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? errorId : undefined}
          onChange={event => setPassphrase(event.target.value)}
        />
        {error && (
          <p id={errorId} className="dialog-message error" role="alert">
            {error}
          </p>
        )}
        <div className="confirmation-actions">
          <button type="button" disabled={busy} onClick={onCancel}>
            Cancel
          </button>
          <button type="submit" className="primary" disabled={busy || !passphrase}>
            {busy ? 'Opening…' : 'Open Status File'}
          </button>
        </div>
      </form>
    </AccessibleModal>
  );
}
