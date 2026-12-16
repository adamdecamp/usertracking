import type {UserExtractionProvenance} from '../domain/tracker-models';

const labels: Record<keyof UserExtractionProvenance, string> = {
  identity: 'Name',
  organization: 'Organization',
  officialEmail: 'Official Email',
  designation: 'Designation',
  accountType: 'Account Type'
};

export function ExtractionProvenancePanel({
  provenance,
  snapshot = false,
  inline = false
}: {
  provenance?: UserExtractionProvenance | undefined;
  snapshot?: boolean | undefined;
  /** Inside the User Record's History, which supplies the heading: no box or heading of its own. */
  inline?: boolean | undefined;
}) {
  const boxClass = inline ? 'provenance-inline' : 'change-box',
    heading = inline ? null : <strong>Where the Details Came From</strong>;
  if (snapshot)
    return (
      <section className={boxClass}>
        {heading}
        <p className="hint">Organization Status Files do not record where these details came from.</p>
      </section>
    );
  const entries = (
    Object.entries(provenance ?? {}) as [
      keyof UserExtractionProvenance,
      NonNullable<UserExtractionProvenance[keyof UserExtractionProvenance]>
    ][]
  ).filter((entry): entry is [keyof UserExtractionProvenance, NonNullable<(typeof entry)[1]>] => !!entry[1]);
  return (
    <section className={boxClass}>
      {heading}
      {entries.length ? (
        <div className="record-meta">
          {entries.map(([field, item]) => (
            <span key={field}>
              {labels[field]}
              <b>{item.source}</b>
              <small title={item.detail}>
                {item.filename ? `${item.filename} · ` : ''}
                {new Date(item.verifiedAtUtc).toLocaleString()}
              </small>
            </span>
          ))}
        </div>
      ) : (
        <p className="hint">
          No source is recorded for these details yet. The next Sync or edit of this record will add it.
        </p>
      )}
    </section>
  );
}
