'use client';

import {useCallback, useEffect, useRef, useState} from 'react';

export type DialogMessageTone = 'ok' | 'error';
export type DialogMessageState = {text: string; tone: DialogMessageTone};

/** The result line of a window: its text and whether it reports a success or a failure. */
export function useDialogMessage() {
  const [message, setMessage] = useState<DialogMessageState>({text: '', tone: 'ok'});
  const show = useCallback((text: string, tone: DialogMessageTone = 'ok') => setMessage({text, tone}), []);
  return [message, show] as const;
}

/**
 * Shows a window's result where the button that caused it is. A failure is an alert in the Overdue colour; a
 * success is a status. It scrolls into view when it changes, so a result never appears out of sight.
 */
export function DialogMessage({message}: {message: DialogMessageState}) {
  const ref = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    if (message.text) ref.current?.scrollIntoView?.({block: 'nearest'});
  }, [message]);
  const error = message.tone === 'error' && Boolean(message.text);
  // The status line is always rendered, empty when there is nothing to report: screen readers often skip a live
  // region that appears together with its text. An alert is read when it appears, so it is added only for a failure.
  return (
    <>
      <p ref={error ? undefined : ref} className="dialog-message ok" role="status">
        {error ? '' : message.text}
      </p>
      {error && (
        <p ref={ref} className="dialog-message error" role="alert">
          {message.text}
        </p>
      )}
    </>
  );
}

/** No result to show: the status line stays rendered and empty. */
export const noDialogMessage: DialogMessageState = {text: '', tone: 'ok'};
