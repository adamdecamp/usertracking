const cleanPrivilegedType = (value: string) =>
  value
    .replace(/[\r\n\u0000-\u001f\u007f]/g, ' ')
    .trim()
    .replace(/^_+/, '')
    .trim();

/**
 * Privileged account types are identifiers, not display names. Store them in a
 * single case so DEV, dev, and Dev cannot become separate filters or report rows.
 */
export function normalizePrivilegedType(value: string) {
  const type = cleanPrivilegedType(value).toUpperCase();
  // SDTA, S_DTA, and S DTA are all the one S-DTA type, so a username or filename spelling cannot split it.
  return /^S[\s_-]*DTA$/.test(type) ? 'S-DTA' : type;
}

/** Privileged types that require DTA Training. A user holding only these types has no 8140 Certification Memo requirement. */
export const dtaPrivilegedTypes = ['DTA', 'S-DTA'] as const;

export function isDtaPrivilegedType(value: string) {
  return (dtaPrivilegedTypes as readonly string[]).includes(normalizePrivilegedType(value));
}

export function normalizePrivilegedTypes(values: Iterable<string>, limit = 50) {
  const normalized: string[] = [];
  const seen = new Set<string>();
  for (const value of values) {
    const type = normalizePrivilegedType(value);
    if (!type || seen.has(type)) continue;
    seen.add(type);
    normalized.push(type);
    if (normalized.length >= limit) break;
  }
  return normalized;
}

export function privilegedTypeMatches(left: string, right: string) {
  const normalizedLeft = normalizePrivilegedType(left),
    normalizedRight = normalizePrivilegedType(right);
  return !!normalizedLeft && normalizedLeft === normalizedRight;
}

export function privilegedTypeFromUsername(value: string) {
  const clean = value.replace(/[\r\n\u0000-\u001f\u007f]/g, ' ').trim(),
    separator = clean.lastIndexOf('_');
  return separator > 0 && separator < clean.length - 1 ? clean.slice(separator + 1) : '';
}

/** Comma-separated privileged usernames, once each. Windows account names ignore case, so JDOE_SA and jdoe_sa are one account; the first spelling is kept. */
export function parsePrivilegedUsernames(value: string) {
  const seen = new Set<string>(),
    usernames: string[] = [];
  for (const item of value.split(',')) {
    const username = item.replace(/[\r\n\u0000-\u001f\u007f]/g, ' ').trim(),
      key = username.toLowerCase();
    if (!username || seen.has(key)) continue;
    seen.add(key);
    usernames.push(username);
    if (usernames.length >= 50) break;
  }
  return usernames;
}

export function privilegedTypesFromUsernames(values: string[]) {
  return normalizePrivilegedTypes(values.map(privilegedTypeFromUsername));
}

export function parsePrivilegedTypes(value: string) {
  return normalizePrivilegedTypes(value.split(','));
}

export function validPrivilegedUsername(value: string) {
  return value.length <= 200 && !/\s|,/.test(value) && !!privilegedTypeFromUsername(value);
}

export function validPrivilegedType(value: string) {
  return value.length > 0 && value.length <= 100;
}
