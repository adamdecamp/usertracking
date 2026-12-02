'use client';
/* eslint-disable @next/next/no-img-element -- The static brand asset must work in the portable Vite build. */
import {useEffect, useRef, useState, useSyncExternalStore} from 'react';
import {useFocusTrap} from './useFocusTrap';

/** False in the server-rendered page and true once React makes it interactive, so an early click is never silently lost. */
const noSubscription = () => () => undefined;
function useInteractive() {
  return useSyncExternalStore(
    noSubscription,
    () => true,
    () => false
  );
}

export function OperatorIdentityGate({
  windowsUser,
  initialName,
  onSave
}: {
  windowsUser: string;
  initialName?: string;
  onSave: (fullName: string) => Promise<void>;
}) {
  const input = useRef<HTMLInputElement>(null),
    screen = useRef<HTMLDivElement>(null),
    [saving, setSaving] = useState(false),
    [error, setError] = useState('');
  useFocusTrap(screen);
  useEffect(() => {
    input.current?.focus();
  }, []);
  return (
    <div
      ref={screen}
      tabIndex={-1}
      className="access-mode-gate"
      role="dialog"
      aria-modal="true"
      aria-labelledby="operator-identity-title"
    >
      <form
        className="access-mode-card operator-identity-card"
        onSubmit={event => {
          event.preventDefault();
          if (saving) return;
          const form = new FormData(event.currentTarget),
            fullName = String(form.get('fullName') ?? '');
          setSaving(true);
          setError('');
          void onSave(fullName)
            .catch(reason =>
              setError(reason instanceof Error ? reason.message : 'The operator profile could not be saved.')
            )
            .finally(() => setSaving(false));
        }}
      >
        <img className="access-mode-logo" src="/raptor-icon.png" alt="" />
        <p className="eyebrow">Verified Operator Identity</p>
        <h2 id="operator-identity-title">Enter Your Full Name</h2>
        <p>
          R.A.P.T.O.R. verified your Windows account as <strong>{windowsUser}</strong>. Enter your full name so audit
          records identify both you and the Windows alias.
        </p>
        <label className="operator-identity-field">
          <span>Full Name</span>
          <input
            ref={input}
            name="fullName"
            defaultValue={initialName}
            autoComplete="name"
            maxLength={100}
            disabled={saving}
            required
          />
        </label>
        {error && (
          <p className="restore-warning" role="alert">
            {error}
          </p>
        )}
        <button className="primary full" type="submit" disabled={saving}>
          {saving ? 'Saving Identity…' : 'Continue'}
        </button>
        <small>
          Your full name is stored only in your protected local Windows profile. The verified Windows alias remains part
          of every recorded identity.
        </small>
      </form>
    </div>
  );
}

export function AccessModeGate({
  onReadOnly,
  onFull,
  onOpenSnapshot
}: {
  onReadOnly: () => void;
  onFull: () => void;
  onOpenSnapshot: (file: File) => void | Promise<void>;
}) {
  const firstAction = useRef<HTMLButtonElement>(null),
    screen = useRef<HTMLDivElement>(null),
    interactive = useInteractive();
  useFocusTrap(screen);
  useEffect(() => {
    if (interactive) firstAction.current?.focus();
  }, [interactive]);
  return (
    <div
      ref={screen}
      tabIndex={-1}
      className="access-mode-gate"
      role="dialog"
      aria-modal="true"
      aria-labelledby="access-mode-title"
    >
      <div className="access-mode-card">
        <img className="access-mode-logo" src="/raptor-icon.png" alt="" />
        <p className="eyebrow">R.A.P.T.O.R. Session</p>
        <h2 id="access-mode-title">Choose Your Access</h2>
        <p>
          Use Read-Only Access to look up user and compliance status without changing shared records. Full Access
          verifies the live database checksum, newest backup, and audit chain before enabling changes.
        </p>
        <div className="access-mode-options">
          <button ref={firstAction} type="button" disabled={!interactive} onClick={onReadOnly}>
            <strong>Read-Only Access</strong>
            <span>Multiple viewers · No editor lock · 15-minute inactivity timeout</span>
          </button>
          <button type="button" className="primary" disabled={!interactive} onClick={onFull}>
            <strong>Full Access</strong>
            <span>Required startup health check · One exclusive editor</span>
          </button>
          <label className="access-import">
            <strong>Open Organization Status File</strong>
            <span>Offline · Damage checked · Read only</span>
            <input
              type="file"
              accept=".json,.raptor-status.json,application/json"
              disabled={!interactive}
              onChange={event => {
                const file = event.target.files?.[0];
                event.currentTarget.value = '';
                if (file) void onOpenSnapshot(file);
              }}
            />
          </label>
        </div>
        <small>
          If startup integrity verification fails, R.A.P.T.O.R. keeps the mapped system available in Read-Only Access
          for review and recovery.
        </small>
      </div>
    </div>
  );
}

export function SessionLock({
  accessMode,
  state,
  message,
  portableHost,
  onReconnect,
  onEndSession
}: {
  accessMode: string;
  state: 'idle' | 'logged-off' | 'blocked';
  message: string;
  portableHost: boolean;
  onReconnect: () => void | Promise<void>;
  onEndSession: () => void | Promise<void>;
}) {
  const closing = state === 'logged-off' && portableHost,
    screen = useRef<HTMLDivElement>(null);
  useFocusTrap(screen);
  return (
    <div
      ref={screen}
      tabIndex={-1}
      className="session-lock"
      role="dialog"
      aria-modal="true"
      aria-labelledby="session-lock-title"
    >
      <div>
        <p className="eyebrow">
          {accessMode === 'read-only' ? 'Read-Only Session' : 'Exclusive Shared-System Session'}
        </p>
        <h2 id="session-lock-title">
          {state === 'idle'
            ? 'Are You Still Active?'
            : closing
              ? 'Closing Application'
              : state === 'logged-off'
                ? 'Logged Off'
                : 'Session Disconnected'}
        </h2>
        <p>{message}</p>
        {!closing && (
          <div className="session-lock-actions">
            <button className="primary" onClick={() => void onReconnect()}>
              {state === 'idle' ? 'Yes, Reconnect Me' : state === 'logged-off' ? 'Reconnect' : 'Try to Reconnect'}
            </button>
            {state === 'blocked' && (
              <button type="button" onClick={() => void onEndSession()}>
                End Session Safely
              </button>
            )}
          </div>
        )}
        <small>
          {closing
            ? 'Reopen the executable to start a new session. Folder mappings will be restored automatically.'
            : state === 'blocked'
              ? 'Ending the session preserves the protected local recovery workspace and releases the editor lock when possible.'
              : accessMode === 'read-only'
                ? 'This session cannot modify the authoritative database.'
                : 'The Windows launcher permits only one writer for each mapped system folder.'}
        </small>
      </div>
    </div>
  );
}
