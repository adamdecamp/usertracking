/**
 * The storage organization to save for a typed name: an existing organization
 * whose name matches ignoring case keeps its own spelling, so "gov" joins GOV
 * instead of becoming a second organization in filters, reports, and contacts.
 */
export function existingOrganizationName(value: string, existing: readonly string[]): string {
  const typed = value.trim(),
    key = typed.toUpperCase();
  return existing.find(item => item.toUpperCase() === key) ?? typed;
}
