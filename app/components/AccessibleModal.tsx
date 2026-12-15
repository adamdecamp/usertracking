'use client';

import {createContext, useCallback, useContext, useEffect, useId, useRef, type ReactNode} from 'react';
import {forgetSavedEntries} from './unsaved-entries';

const modalStack: string[] = [];
export const focusableSelector =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';
/** What Tab stops on: a "View Details" or "Show Files" line is a control too. */
export const controlSelector = `${focusableSelector}, summary`;
export const visibleControls = (root: HTMLElement) =>
  Array.from(root.querySelectorAll<HTMLElement>(controlSelector)).filter(item => item.offsetParent !== null);
export const unsavedChangesPrompt =
  'Close this window? Anything you entered here that has not been saved will be lost.';

type MarkSaved = (section?: Element | null) => void;
const MarkSavedContext = createContext<MarkSaved>(() => {});
/**
 * Tells the surrounding window that entries are saved, so closing it no longer asks about unsaved work.
 * Pass the element that holds the saved fields to clear only those; fields changed elsewhere in the window
 * still ask. Call it with no argument only when nothing else in the window can hold unsaved entries.
 * A null element (a section that is not on screen) clears nothing.
 */
export function useMarkSaved(): MarkSaved {
  return useContext(MarkSavedContext);
}

export function AccessibleModal({
  label,
  onClose,
  children,
  closeDisabled = false,
  backdropClassName = '',
  contentClassName = '',
  showClose = true
}: {
  label: string;
  onClose: () => void;
  children: ReactNode;
  closeDisabled?: boolean;
  backdropClassName?: string;
  contentClassName?: string;
  showClose?: boolean;
}) {
  const id = useId(),
    dialogRef = useRef<HTMLDivElement>(null),
    returnFocus = useRef<HTMLElement | null>(null),
    closeRef = useRef(onClose),
    changed = useRef(new Set<HTMLElement>());
  useEffect(() => {
    closeRef.current = onClose;
  }, [onClose]);
  // Every field the operator changed stays marked until the window says the section holding it was saved.
  const markSaved = useCallback<MarkSaved>(section => forgetSavedEntries(changed.current, section), []);
  // Escape, a click outside the window, or × must not silently throw away typed or selected values.
  const requestClose = () => {
    if (changed.current.size > 0 && !window.confirm(unsavedChangesPrompt)) return;
    closeRef.current();
  };
  const requestCloseRef = useRef(requestClose);
  useEffect(() => {
    requestCloseRef.current = requestClose;
  });
  useEffect(() => {
    returnFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    modalStack.push(id);
    const dialog = dialogRef.current,
      focusable = Array.from(dialog?.querySelectorAll<HTMLElement>(focusableSelector) ?? []); // Start on the first real control; the close button is still one Shift+Tab away.
    (focusable.find(item => !item.classList.contains('close')) ?? focusable[0] ?? dialog)?.focus();
    const markDirty = (event: Event) => {
      const target = event.target;
      if (event.isTrusted && target instanceof HTMLElement && !target.closest('[data-ignore-unsaved]'))
        changed.current.add(target);
    };
    // A button that chooses a pending change (data-marks-unsaved) counts as an entry too, like the checkbox it replaced.
    const markChoice = (event: Event) => {
      const choice = event.target instanceof Element ? event.target.closest<HTMLElement>('[data-marks-unsaved]') : null;
      if (event.isTrusted && choice) changed.current.add(choice);
    };
    dialog?.addEventListener('input', markDirty);
    dialog?.addEventListener('change', markDirty);
    dialog?.addEventListener('click', markChoice);
    const keydown = (event: KeyboardEvent) => {
      if (modalStack.at(-1) !== id) return;
      if (event.key === 'Escape' && !closeDisabled) {
        event.preventDefault();
        requestCloseRef.current();
        return;
      }
      if (event.key !== 'Tab' || !dialog) return;
      // Notifications float above the window, so Tab goes through the window's controls, then any notifications, then back.
      const area = document.querySelector<HTMLElement>('.notification-center'),
        active = document.activeElement,
        inNotes = !!area && area.contains(active);
      if (!dialog.contains(active) && !inNotes) return;
      const own = visibleControls(dialog),
        notes = area ? visibleControls(area) : [],
        group = inNotes ? notes : own,
        next = (inNotes ? own : notes).length ? (inNotes ? own : notes) : group;
      if (!own.length && !notes.length) {
        event.preventDefault();
        dialog.focus();
        return;
      }
      if (event.shiftKey && (!group.length || active === group[0] || active === dialog)) {
        event.preventDefault();
        next.at(-1)?.focus();
      } else if (!event.shiftKey && (!group.length || active === group.at(-1))) {
        event.preventDefault();
        next[0]?.focus();
      }
    };
    document.addEventListener('keydown', keydown);
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    return () => {
      dialog?.removeEventListener('input', markDirty);
      dialog?.removeEventListener('change', markDirty);
      dialog?.removeEventListener('click', markChoice);
      document.removeEventListener('keydown', keydown);
      const index = modalStack.lastIndexOf(id);
      if (index >= 0) modalStack.splice(index, 1);
      if (!modalStack.length) document.body.style.overflow = previousOverflow;
      queueMicrotask(() => returnFocus.current?.focus());
    };
  }, [closeDisabled, id]);
  return (
    <div
      className={`backdrop ${backdropClassName}`.trim()}
      onMouseDown={event => {
        if (event.target === event.currentTarget && !closeDisabled) requestClose();
      }}
    >
      <div
        ref={dialogRef}
        className={`modal ${contentClassName}`.trim()}
        role="dialog"
        aria-modal="true"
        aria-label={label}
        tabIndex={-1}
      >
        {showClose && (
          <button
            type="button"
            className="close"
            aria-label={`Close ${label}`}
            disabled={closeDisabled}
            onClick={requestClose}
          >
            ×
          </button>
        )}
        <MarkSavedContext.Provider value={markSaved}>{children}</MarkSavedContext.Provider>
      </div>
    </div>
  );
}
