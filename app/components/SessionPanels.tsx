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
          {saving ? 'Saving Name…' : 'Save Name'}
        </button>
        <small>
          Your full name is saved in your Windows profile on this computer. Audit entries always show it with your
          Windows account.
        </small>
      </form>
    </div>
  );
}

export function AccessModeGate({
  onReadOnly,
  onFull,
  onOpenSnapshot,
  blocked = false
}: {
  onReadOnly: () => void;
  onFull: () => void;
  onOpenSnapshot: (file: File) => void | Promise<void>;
  /** A window open above this screen (the status file passphrase) holds the keyboard until it closes. */
  blocked?: boolean;
}) {
  const firstAction = useRef<HTMLButtonElement>(null),
    screen = useRef<HTMLDivElement>(null),
    interactive = useInteractive();
  useFocusTrap(screen, !blocked);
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
        <p>Choose how you will work this session. You can switch later.</p>
        <div className="access-mode-options">
          <button ref={firstAction} type="button" disabled={!interactive} onClick={onReadOnly}>
            <strong>Read-Only Access</strong>
            <span>Look up users and compliance. Others can view at the same time. Closes after 15 idle minutes.</span>
          </button>
          <button type="button" className="primary" disabled={!interactive} onClick={onFull}>
            <strong>Full Access</strong>
            <span>Add, change and Sync records. One person at a time. Checks the records first.</span>
          </button>
          <label className="access-import">
            <strong>Open Organization Status File</strong>
            <span>View a status file someone sent you. Nothing can be changed.</span>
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
          If the records check finds a problem, you can still open the system in Read-Only Access and use the Recovery
          Center.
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
        <p className="eyebrow">{accessMode === 'read-only' ? 'Read-Only Session' : 'Full Access Session'}</p>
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
            ? 'Open R.A.P.T.O.R. again to start a new session. Your folder mappings are kept.'
            : state === 'blocked'
              ? 'Ending the session keeps your local copy for recovery and releases Full Access if it can.'
              : accessMode === 'read-only'
                ? 'This session cannot change the records.'
                : 'Only one person can have Full Access to a system folder at a time.'}
        </small>
      </div>
    </div>
  );
}
