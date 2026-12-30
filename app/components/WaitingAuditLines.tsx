import type {WaitingAuditWords} from '../application/waiting-audit';
import type {WaitingAuditLine} from '../infrastructure/launcher-response-decoders';

/** The block of the Audit Log window for lines that wait for Commit, apart from the verified entries. */
export function WaitingAuditLines({words, lines}: {words: WaitingAuditWords; lines: WaitingAuditLine[]}) {
  return (
    <section className="waiting-audit" aria-label="Waiting for Commit">
      <h3>{words.title}</h3>
      <p className="hint">{words.note}</p>
      {lines.length > 0 && (
        <div className="audit-list">
          {lines.map((line, index) => (
            <article key={index}>
              <div>
                <strong>Kept {new Date(line.timestampUtc).toLocaleString()}</strong>
                {/* A line about a file move gets the operator who commits. */}
                <small>{line.actor || 'Operator Added at Commit'}</small>
              </div>
              <p>{line.action}</p>
            </article>
          ))}
        </div>
      )}
      {words.more && <p className="hint">{words.more}</p>}
    </section>
  );
}
