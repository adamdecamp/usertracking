import type {UserExtractionProvenance} from '../domain/tracker-models';

const labels: Record<keyof UserExtractionProvenance, string> = {
  identity: 'Name',
  organization: 'Storage Organization',
  officialEmail: 'Official Email',
  designation: 'Designation',
  accountType: 'Account Type'
};

export function ExtractionProvenancePanel({
  provenance,
  snapshot = false
}: {
  provenance?: UserExtractionProvenance;
  snapshot?: boolean;
}) {
  if (snapshot)
    return (
      <section className="change-box">
        <strong>Where the Details Came From</strong>
        <p className="hint">Organization snapshots do not include source metadata.</p>
      </section>
    );
  const entries = (
    Object.entries(provenance ?? {}) as [
      keyof UserExtractionProvenance,
      NonNullable<UserExtractionProvenance[keyof UserExtractionProvenance]>
    ][]
  ).filter((entry): entry is [keyof UserExtractionProvenance, NonNullable<(typeof entry)[1]>] => !!entry[1]);
  return (
    <section className="change-box">
      <strong>Where the Details Came From</strong>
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
