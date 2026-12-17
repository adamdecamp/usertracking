'use client';

import {createContext, useCallback, useContext, useEffect, useId, useRef, type ReactNode} from 'react';
import {requestConfirmation} from './ConfirmationCenter';
import {lockBodyScroll, unlockBodyScroll} from './body-scroll-lock';
import {forgetSavedEntries} from './unsaved-entries';

const modalStack: string[] = [];
export const focusableSelector =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';
/** What Tab stops on: a "View Details" or "Show Files" line is a control too. */
export const controlSelector = `${focusableSelector}, summary`;
export const visibleControls = (root: HTMLElement) =>
  Array.from(root.querySelectorAll<HTMLElement>(controlSelector)).filter(item => item.offsetParent !== null);
export const unsavedChangesTitle = 'Close this window?',
  unsavedChangesSummary = 'Anything you entered here that has not been saved will be lost.',
  unsavedChangesPrompt = `${unsavedChangesTitle} ${unsavedChangesSummary}`;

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

type LeaveWindow = (leave: () => void, confirmLabel: string, pending?: boolean) => Promise<void>;
const LeaveWindowContext = createContext<LeaveWindow>(async leave => leave());
/**
 * Lets a control inside the window swap it for another window (such as Open SAAR Requests) without silently throwing
 * away unsaved entries: when a field was changed, or pending says the section holds an unsaved choice, the operator is
 * asked first, the same way × asks. Leaving forgets the window's changed fields, since they are no longer on screen.
 */
export function useLeaveWindow(): LeaveWindow {
  return useContext(LeaveWindowContext);
}

export function AccessibleModal({
  label,
  onClose,
  children,
  closeDisabled = false,
  backdropClassName = '',
  contentClassName = '',
  showClose = true,
  labelledBy
}: {
  label: string;
  /** The id of the window's visible title; without it the window names itself after its first h2, then after label. */
  labelledBy?: string;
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
    changed = useRef(new Set<HTMLElement>()),
    asking = useRef(false);
  useEffect(() => {
    closeRef.current = onClose;
  }, [onClose]);
  // Every field the operator changed stays marked until the window says the section holding it was saved.
  const markSaved = useCallback<MarkSaved>(section => forgetSavedEntries(changed.current, section), []);
  // Escape, a click outside the window, or × must not silently throw away typed or selected values.
  // A field that left the screen (another page or view) can still hold a choice, so a submitted form clears its own
  // fields with markSaved. The question opens in the app's own confirmation window, once, however many times Escape
  // or × is pressed while it is open.
  const requestClose = async () => {
    if (asking.current) return;
    if (changed.current.size > 0) {
      asking.current = true;
      const discard = await requestConfirmation({
        title: unsavedChangesTitle,
        summary: unsavedChangesSummary,
        confirmLabel: 'Discard and Close',
        cancelLabel: 'Keep Editing'
      });
      asking.current = false;
      if (!discard) return;
    }
    closeRef.current();
  };
  const leaveWindow = useCallback<LeaveWindow>(async (leave, confirmLabel, pending = false) => {
    if (asking.current) return;
    if (pending || changed.current.size > 0) {
      asking.current = true;
      const discard = await requestConfirmation({
        title: unsavedChangesTitle,
        summary: unsavedChangesSummary,
        confirmLabel,
        cancelLabel: 'Keep Editing'
      });
      asking.current = false;
      if (!discard) return;
    }
    changed.current.clear();
    leave();
  }, []);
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
        void requestCloseRef.current();
        return;
      }
      if (event.key !== 'Tab' || !dialog) return;
      // Notifications float above the window, so Tab goes through the window's controls, then any notifications, then back.
      // Focus left on the page behind (a button that removed itself) comes back into the window, not the page.
      const area = document.querySelector<HTMLElement>('.notification-center'),
        active = document.activeElement,
        inNotes = !!area && area.contains(active);
      // Focus inside another blocking screen (the session lock) stays there; that screen's own trap handles Tab.
      if (
        active instanceof HTMLElement &&
        active !== document.body &&
        !dialog.contains(active) &&
        active.closest('[aria-modal="true"]')
      )
        return;
      if (!dialog.contains(active) && !inNotes) {
        const own = visibleControls(dialog);
        event.preventDefault();
        ((event.shiftKey ? own.at(-1) : own[0]) ?? dialog).focus();
        return;
      }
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
    lockBodyScroll(document.body, id);
    return () => {
      dialog?.removeEventListener('input', markDirty);
      dialog?.removeEventListener('change', markDirty);
      dialog?.removeEventListener('click', markChoice);
      document.removeEventListener('keydown', keydown);
      const index = modalStack.lastIndexOf(id);
      if (index >= 0) modalStack.splice(index, 1);
      unlockBodyScroll(document.body, id);
      queueMicrotask(() => returnFocus.current?.focus());
    };
  }, [closeDisabled, id]);
  // Screen readers read the visible title as the window's name, so the two never differ; label stays as the fallback.
  useEffect(() => {
    const dialog = dialogRef.current;
    if (!dialog || labelledBy) return;
    const name = () => {
      const heading = Array.from(dialog.querySelectorAll('h2')).find(
        item => item.closest('[role="dialog"]') === dialog
      );
      if (heading) {
        if (!heading.id) heading.id = `${id}-title`;
        if (dialog.getAttribute('aria-labelledby') !== heading.id) dialog.setAttribute('aria-labelledby', heading.id);
      } else dialog.removeAttribute('aria-labelledby');
    };
    name();
    const observer = new MutationObserver(name);
    observer.observe(dialog, {childList: true, subtree: true});
    return () => observer.disconnect();
  }, [id, labelledBy]);
  return (
    <div
      className={`backdrop ${backdropClassName}`.trim()}
      onMouseDown={event => {
        if (event.target === event.currentTarget && !closeDisabled) void requestClose();
      }}
    >
      <div
        ref={dialogRef}
        className={`modal ${contentClassName}`.trim()}
        role="dialog"
        aria-modal="true"
        aria-label={label}
        aria-labelledby={labelledBy}
        tabIndex={-1}
      >
        {showClose && (
          <button
            type="button"
            className="close"
            aria-label={`Close ${label}`}
            disabled={closeDisabled}
            onClick={() => void requestClose()}
          >
            ×
          </button>
        )}
        <MarkSavedContext.Provider value={markSaved}>
          <LeaveWindowContext.Provider value={leaveWindow}>{children}</LeaveWindowContext.Provider>
        </MarkSavedContext.Provider>
      </div>
    </div>
  );
}
