import {artifactKinds} from '../filename-utils.ts';
import type {RecognitionAlias, UserRecord} from '../domain/tracker-models.ts';
import type {RenamerAnalysis} from '../document-renamer-utils.ts';
import type {RenamerItem} from '../tracker-workflow-types.ts';
import {useState} from 'react';
import {
  aliasOrganizationEdit,
  editRecognitionAlias,
  revokeRecognitionAlias
} from '../application/recognition-alias-service.ts';

type AliasBridge = {
  aliases: RecognitionAlias[];
  users: UserRecord[];
  operator: string;
  save: (aliases: RecognitionAlias[], action: string, users?: UserRecord[]) => Promise<void>;
};
const aliasBridge: AliasBridge = {
  aliases: [],
  users: [],
  operator: '',
  save: async () => {
    throw new Error('The approved filename patterns are not ready.');
  }
};
export function configureRecognitionAliasBridge(value: AliasBridge) {
  Object.assign(aliasBridge, value);
}
export function recognitionAliasSnapshot() {
  return aliasBridge;
}

export function RenamerReviewCard({
  item,
  target,
  duplicate,
  applying,
  similarCount,
  onUpdate,
  onApplySimilar,
  onPreview
}: {
  item: RenamerItem;
  target?: string | undefined;
  duplicate: boolean;
  applying: boolean;
  similarCount: number;
  onUpdate: (change: Partial<RenamerItem>) => void;
  onApplySimilar: () => void;
  onPreview: () => void;
}) {
  return (
    <details className={`renamer-card ${item.confidence.toLowerCase()}`}>
      <summary>
        <input
          type="checkbox"
          aria-label={`Select ${item.filename}`}
          checked={item.selected}
          disabled={!target || duplicate || applying}
          onClick={event => event.stopPropagation()}
          onChange={event => onUpdate({selected: event.target.checked})}
        />
        <span>
          <strong>{item.filename}</strong>
          <small>{item.path}</small>
        </span>
        <span
          className={`status ${duplicate ? 'missing' : item.confidence === 'High' ? 'current' : item.confidence === 'Review' ? 'due' : 'missing'}`}
        >
          {duplicate ? 'Collision' : item.confidence}
        </span>
      </summary>
      <div className="renamer-target">
        <small>Proposed Filename</small>
        <code>{target ?? 'Complete the highlighted fields to create a valid filename.'}</code>
        {duplicate && <b>Duplicate proposed name—review before renaming.</b>}
        {item.score !== undefined && (
          <small>
            Match Score: {Math.round(item.score * 100)}% · Lead Over Next Match: {Math.round((item.margin ?? 0) * 100)}%
          </small>
        )}
      </div>
      {item.error && <p className="restore-warning">{item.error}</p>}
      <div className="form-grid renamer-fields">
        <label>
          Last Name
          <input value={item.last} onChange={event => onUpdate({last: event.target.value})} />
        </label>
        <label>
          First Name
          <input value={item.first} onChange={event => onUpdate({first: event.target.value})} />
        </label>
        <label>
          Organization (Containing Folder)
          <input readOnly value={item.organization} />
        </label>
        <label>
          Signed / Certification Date
          <input type="date" value={item.date} onChange={event => onUpdate({date: event.target.value})} />
        </label>
        <label>
          Document Type
          <select
            value={item.kind}
            onChange={event =>
              onUpdate({kind: event.target.value, role: event.target.value === 'SAAR' ? item.role : ''})
            }
          >
            <option value="">Select Document Type</option>
            {artifactKinds.map(kind => (
              <option key={kind}>{kind}</option>
            ))}
          </select>
        </label>
        {item.kind === 'SAAR' && (
          <label>
            SAAR Role
            <select
              value={item.role}
              onChange={event => onUpdate({role: event.target.value as RenamerAnalysis['role']})}
            >
              <option value="">Select Role</option>
              <option value="GEN">General (GEN)</option>
              <option value="PRIV">Privileged (PRIV)</option>
            </select>
          </label>
        )}
        {item.kind === 'SAAR' && item.role === 'PRIV' && (
          <label>
            Privileged User Type
            <input
              value={item.privilegedType}
              onChange={event => onUpdate({privilegedType: event.target.value})}
              placeholder="ADMIN, DTA, S-DTA, etc."
            />
          </label>
        )}
      </div>
      {item.normalizedPattern && (
        <div className="renamer-evidence">
          <span>Read from Filename</span>
          <small>{item.normalizedPattern.split('|').join(' · ')}</small>
        </div>
      )}
      {!!item.candidates?.length && (
        <fieldset className="renamer-evidence">
          <legend>Closest User Records</legend>
          {item.candidates.slice(0, 3).map((candidate, index) => (
            <label key={candidate.userId}>
              <input
                type="radio"
                name={`candidate-${item.id}`}
                defaultChecked={index === 0}
                onChange={() =>
                  onUpdate({last: candidate.last, first: candidate.first, organization: candidate.organization})
                }
              />
              {candidate.last}, {candidate.first} · {candidate.organization} · {Math.round(candidate.score * 100)}% —{' '}
              {candidate.reasons.join('; ')}
            </label>
          ))}
        </fieldset>
      )}
      <div className="renamer-evidence">
        <span>
          {item.pagesRead
            ? `${item.pagesRead} of ${item.totalPages} pages read`
            : item.error
              ? 'Manual review needed'
              : 'PDF text read'}
        </span>
        {item.evidence.map((entry, index) => (
          <small key={index}>{entry}</small>
        ))}
        {item.normalizedPattern && item.decisionSource !== 'automatic' && item.decisionSource !== 'alias' && (
          <small>
            Renaming this file also approves its filename pattern for similar files later (see Approved Filename
            Patterns). Those files must still meet every naming rule.
          </small>
        )}
        {similarCount > 1 && (
          <button type="button" onClick={onApplySimilar}>
            Apply to {similarCount} Similar Files
          </button>
        )}
        <button type="button" onClick={onPreview}>
          Open PDF Preview
        </button>
      </div>
    </details>
  );
}

/**
 * An alias's organization is saved once, when the operator leaves the box or presses Enter, not on every
 * keystroke: each save is audited, and a half-typed organization must never route evidence. A blank or
 * unchanged entry saves nothing, and Escape restores the saved organization.
 */
function AliasOrganizationInput({alias, onSave}: {alias: RecognitionAlias; onSave: (organization: string) => void}) {
  const [draft, setDraft] = useState(alias.organization);
  const commit = () => {
    const organization = aliasOrganizationEdit(alias.organization, draft);
    if (organization) onSave(organization);
    else setDraft(alias.organization);
  };
  return (
    <input
      aria-label={`Organization for ${alias.originalFilename}`}
      maxLength={200}
      value={draft}
      onChange={event => setDraft(event.target.value)}
      onBlur={commit}
      onKeyDown={event => {
        if (event.key === 'Enter') event.currentTarget.blur();
        else if (event.key === 'Escape') {
          // Escape undoes this field only; stopping it here keeps the Document Renamer window from closing too.
          event.stopPropagation();
          setDraft(alias.organization);
        }
      }}
    />
  );
}

export function RecognitionAliasPanel() {
  const {aliases, users, operator, save} = aliasBridge,
    onEdit = (alias: RecognitionAlias, change: Pick<RecognitionAlias, 'organization' | 'artifactKind' | 'userId'>) =>
      void save(
        editRecognitionAlias(aliases, alias.id, change),
        `RECOGNITION ALIAS EDITED: ${alias.id}; pattern ${alias.normalizedPattern}`
      ),
    onRevoke = (alias: RecognitionAlias) => {
      const result = revokeRecognitionAlias(aliases, users, alias.id, operator, new Date().toISOString());
      void save(
        result.aliases,
        `RECOGNITION ALIAS REVOKED: ${alias.id}; ${result.affected} associated evidence record${result.affected === 1 ? '' : 's'} flagged for review`,
        result.users
      );
    };
  const active = aliases.filter(alias => !alias.revokedAtUtc);
  return (
    <details className="renamer-group">
      <summary>Approved Filename Patterns ({active.length})</summary>
      <p>
        Approved filename patterns are checked first when matching. Edit or revoke them here. Revoking one flags the
        records it matched for review; it never moves evidence on its own.
      </p>
      {active.map(alias => (
        <div className="system-actions" key={alias.id}>
          <code>{alias.normalizedPattern}</code>
          <small>
            {alias.originalFilename} · Approved {new Date(alias.createdAtUtc).toLocaleString()} by {alias.operator}
          </small>
          <AliasOrganizationInput
            key={`${alias.id}:${alias.organization}`}
            alias={alias}
            onSave={organization =>
              onEdit(alias, {organization, artifactKind: alias.artifactKind, userId: alias.userId})
            }
          />
          <select
            aria-label={`Document type for ${alias.originalFilename}`}
            value={alias.artifactKind ?? ''}
            onChange={event =>
              onEdit(alias, {organization: alias.organization, artifactKind: event.target.value, userId: alias.userId})
            }
          >
            <option value="">No Document Type</option>
            {artifactKinds.map(kind => (
              <option key={kind}>{kind}</option>
            ))}
          </select>
          <select
            aria-label={`User for ${alias.originalFilename}`}
            value={alias.userId ?? ''}
            onChange={event =>
              onEdit(alias, {
                organization: alias.organization,
                artifactKind: alias.artifactKind,
                userId: event.target.value || undefined
              })
            }
          >
            <option value="">No User</option>
            {users
              .filter(
                user => user.organization.localeCompare(alias.organization, undefined, {sensitivity: 'accent'}) === 0
              )
              .map(user => (
                <option value={user.id} key={user.id}>
                  {user.last}, {user.first}
                </option>
              ))}
          </select>
          <button type="button" onClick={() => onRevoke(alias)}>
            Revoke
          </button>
        </div>
      ))}
      {!active.length && <div className="empty">No approved filename patterns.</div>}
    </details>
  );
}
