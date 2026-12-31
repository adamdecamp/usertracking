import {auditEntryParts} from './audit-entry.ts';

/**
 * The audit line of a foreground Commit with the launcher's step times at its end ("; COMMIT TIMES: ..."). The launcher
 * answers the same times in several texts, the fullest first (PortableCommitTimes.cs, which also words them for a
 * background Commit's own line). The first one is taken that adds no audit entry and cuts nothing of the line; the line
 * stays as it is when none does, or when the launcher sent no times.
 */
export function withCommitTimes(line: string, texts: readonly string[] = []) {
  const parts = auditEntryParts(line),
    fits = texts.find(text => {
      const timed = auditEntryParts(line + text);
      return timed.length === parts.length && timed.at(-1)?.endsWith(text);
    });
  return line + (fits ?? '');
}
