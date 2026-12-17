import {matchesSaarTemplateName} from '../domain/saar-request-returns.ts';

/**
 * The blank DD 2875 file names this computer already read for each system, kept in memory for the session. SAAR Requests
 * records them when it reads the system's templates; Sync uses them to recognize a returned blank form, and never reads
 * the template list itself. With nothing held, Sync skips that check.
 */
const held = new Map<string, string[]>();

export function rememberSaarTemplateNames(systemId: string, names: readonly string[]) {
  const kept = names.map(name => name.trim()).filter(Boolean);
  if (kept.length) held.set(systemId, kept);
  else held.delete(systemId);
}

export function heldSaarTemplateNames(systemId: string): readonly string[] {
  return held.get(systemId) ?? [];
}

/** True when the file carries one of the system's held blank-form names, so Sync reads its form while it has the bytes. */
export function isHeldSaarTemplateName(systemId: string, filename: string) {
  return matchesSaarTemplateName(filename, heldSaarTemplateNames(systemId));
}
