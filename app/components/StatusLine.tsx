import type {ReactNode} from 'react';

/**
 * A polite status line that is always rendered, empty while there is nothing to report. Screen readers often skip a
 * live region that appears together with its text, so the line exists before its first message.
 */
export function StatusLine({message, className = 'renamer-message'}: {message?: ReactNode; className?: string}) {
  return (
    <p className={className} aria-live="polite">
      {message || ''}
    </p>
  );
}
