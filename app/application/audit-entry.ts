/**
 * The launcher keeps at most 500 characters of an audit entry, and entries used to be cut to that length before they
 * were sent, so the end of a long entry (an exception reason, a long system edit) was silently lost from the
 * tamper-evident log. A long entry is now written as several consecutive entries instead.
 */
export const auditEntryLimit = 480;
export const auditContinuationPrefix = '(continued) ';
const maxAuditEntryParts = 20;
const shortenedMarker = ' … (entry shortened)';

/** One audit action as the entries to write: one line each, at most `limit` characters, in order. */
export function auditEntryParts(action: string, limit = auditEntryLimit): string[] {
  let rest = action.replace(/[\r\n\u0000-\u001f\u007f]/g, ' ').trim();
  const parts: string[] = [],
    // Shorter parts, more of them: the same text fits before an entry is shortened.
    maxParts = Math.ceil((maxAuditEntryParts * auditEntryLimit) / limit);
  while (rest) {
    const prefix = parts.length ? auditContinuationPrefix : '',
      room = limit - prefix.length;
    if (parts.length === maxParts - 1 && rest.length > room) {
      parts.push(prefix + rest.slice(0, room - shortenedMarker.length).trimEnd() + shortenedMarker);
      break;
    }
    if (rest.length <= room) {
      parts.push(prefix + rest);
      break;
    }
    // Prefer to end a part after a "; " that separates two changes, then at a space, and only then mid-word.
    const semicolon = rest.lastIndexOf('; ', room - 1),
      space = rest.lastIndexOf(' ', room);
    const cut = semicolon >= room / 2 ? semicolon + 1 : space >= room / 2 ? space : room;
    parts.push(prefix + rest.slice(0, cut).trimEnd());
    rest = rest.slice(cut).trimStart();
  }
  return parts;
}
