/** A window section that can say whether a changed field is inside it, such as a DOM element. */
export type EntrySection<Field> = {contains(field: Field): boolean};

/**
 * Forgets the changed fields a window has saved. With no section every field is forgotten; with a section only the
 * fields inside it are; a missing section (null, not on screen) forgets nothing, so unsaved entries still ask.
 */
export function forgetSavedEntries<Field>(changed: Set<Field>, section?: EntrySection<Field> | null) {
  if (section === undefined) {
    changed.clear();
    return;
  }
  if (!section) return;
  for (const field of changed) if (section.contains(field)) changed.delete(field);
}
