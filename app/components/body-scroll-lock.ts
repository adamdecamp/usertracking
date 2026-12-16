/**
 * Page scrolling is switched off while any window is open and switched back on when the last one closes.
 * The page's own value is saved once, when the first window opens. Saving it per window would let a window
 * that opened over another one save "hidden" and put it back after everything had closed, which left the
 * main screen with no scroll bar.
 */
type ScrollTarget = {style: {overflow: string}};

const holders = new Set<string>();
let pageOverflow: string | null = null;

export function lockBodyScroll(target: ScrollTarget, holder: string) {
  if (!holders.size) pageOverflow = target.style.overflow;
  holders.add(holder);
  target.style.overflow = 'hidden';
}

export function unlockBodyScroll(target: ScrollTarget, holder: string) {
  if (!holders.delete(holder) || holders.size) return;
  target.style.overflow = pageOverflow ?? '';
  pageOverflow = null;
}
