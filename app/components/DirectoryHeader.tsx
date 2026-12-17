import {useState, type Dispatch, type SetStateAction} from 'react';
import {
  complianceFilterAll,
  complianceFilterChoices,
  complianceFilterOnlyUnderException,
  complianceLabels
} from '../application/user-compliance';
import {
  type AccountFilter,
  type ArtifactFilter,
  accountFilters,
  activeOnlyAccountFilter,
  artifactFilters,
  defaultAccountFilter,
  type EmailFilter,
  emailFilters,
  isOneOf,
  type RoleFilter,
  roleFilters,
  type SaarFilter,
  saarFilters,
  type StatusFilter,
  statusFilters
} from '../application/directory-filters';

type Setter = Dispatch<SetStateAction<string>>;

type DirectoryHeaderProps = {
  title?: string | undefined;
  canWrite: boolean;
  hasSystem: boolean;
  hasUsers: boolean;
  hasVisibleUsers: boolean;
  query: string;
  accountFilter: AccountFilter;
  emailFilter: EmailFilter;
  saarFilter: SaarFilter;
  organizationFilter: string;
  affiliationFilter: string;
  roleFilter: RoleFilter;
  privilegedTypeFilter: string;
  artifactFilter: ArtifactFilter;
  statusFilter: StatusFilter;
  complianceFilter: string;
  organizations: string[];
  affiliatedOrganizations: string[];
  privilegedTypes: string[];
  artifactKinds: readonly string[];
  directoryColumns: readonly (readonly [string, string])[];
  visibleColumnKinds: string[];
  setQuery: Setter;
  setAccountFilter: (value: AccountFilter) => void;
  setEmailFilter: (value: EmailFilter) => void;
  setSaarFilter: (value: SaarFilter) => void;
  setOrganizationFilter: Setter;
  setAffiliationFilter: Setter;
  setRoleFilter: (value: RoleFilter) => void;
  setPrivilegedTypeFilter: Setter;
  setArtifactFilter: (value: ArtifactFilter) => void;
  setStatusFilter: (value: StatusFilter) => void;
  setComplianceFilter: Setter;
  setVisibleColumnKinds: (value: string[]) => void;
  onFiltersChanged: () => void;
  onReset: () => void;
  onSnapshot: () => void;
  onContacts: () => void;
  onExport: () => void;
  onAdd: () => void;
};

type QuickView = {
  label: string;
  /** The view also sets User Status to Active users only, the users the matching dashboard figure counts. */
  activeOnly?: true;
  matches: (props: DirectoryHeaderProps) => boolean;
  apply: (props: DirectoryHeaderProps) => void;
};

/**
 * One-click views for the questions operators ask most. Each starts from the default filters, so a view never
 * combines with a forgotten filter. Overdue, Due Within 30 Days and Missing Items also choose Active users only, so
 * they list the users the dashboard figures of the same name count (In Progress users are counted on their own).
 */
const quickViews: QuickView[] = [
  {
    label: 'Not Compliant',
    matches: props => props.complianceFilter === complianceLabels.notCompliant,
    apply: props => props.setComplianceFilter(complianceLabels.notCompliant)
  },
  {
    label: 'Only Under Exception',
    matches: props => props.complianceFilter === complianceFilterOnlyUnderException,
    apply: props => props.setComplianceFilter(complianceFilterOnlyUnderException)
  },
  {
    label: 'Overdue',
    activeOnly: true,
    matches: props => props.statusFilter === 'Overdue' && props.accountFilter === activeOnlyAccountFilter,
    apply: props => {
      props.setAccountFilter(activeOnlyAccountFilter);
      props.setStatusFilter('Overdue');
    }
  },
  {
    label: 'Due Within 30 Days',
    activeOnly: true,
    matches: props => props.statusFilter === 'Due Within 30 Days' && props.accountFilter === activeOnlyAccountFilter,
    apply: props => {
      props.setAccountFilter(activeOnlyAccountFilter);
      props.setStatusFilter('Due Within 30 Days');
    }
  },
  {
    label: 'Missing Items',
    activeOnly: true,
    matches: props => props.statusFilter === 'Missing' && props.accountFilter === activeOnlyAccountFilter,
    apply: props => {
      props.setAccountFilter(activeOnlyAccountFilter);
      props.setStatusFilter('Missing');
    }
  },
  {
    label: 'SAAR Missing',
    matches: props => props.saarFilter === 'SAAR missing',
    apply: props => props.setSaarFilter('SAAR missing')
  },
  {
    label: 'Official Email Missing',
    matches: props => props.emailFilter === 'Official Email missing',
    apply: props => props.setEmailFilter('Official Email missing')
  }
];

export function DirectoryHeader(props: DirectoryHeaderProps) {
  const [moreOpen, setMoreOpen] = useState(false);
  const change = (setter: Setter) => (event: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => {
    setter(event.target.value);
    props.onFiltersChanged();
  };
  // Fixed-choice filters accept only their listed choices, which are exactly the options their selects render.
  function choose<T extends string>(options: readonly T[], setter: (value: T) => void) {
    return (event: React.ChangeEvent<HTMLSelectElement>) => {
      const value = event.target.value;
      if (isOneOf(options, value)) setter(value);
      props.onFiltersChanged();
    };
  }
  // Highlight any filter that is narrowing the list, so nothing filters silently.
  const on = (active: boolean) => (active ? 'active' : undefined);
  const shownActive = [
    !!props.query.trim(),
    props.complianceFilter !== complianceFilterAll,
    props.statusFilter !== 'All statuses',
    props.organizationFilter !== 'All organizations'
  ];
  const moreActive = [
    props.accountFilter !== defaultAccountFilter,
    props.artifactFilter !== 'All artifacts',
    props.roleFilter !== 'All roles',
    props.privilegedTypeFilter !== 'All privileged user types',
    props.saarFilter !== 'All SAAR statuses',
    props.emailFilter !== 'All email statuses',
    props.affiliationFilter !== 'All affiliated organizations'
  ].filter(Boolean).length;
  const activeCount = shownActive.filter(Boolean).length + moreActive,
    anyActive = activeCount > 0;
  // A narrowing filter is never hidden: More Filters stays open while one of its filters is set.
  const showMore = moreOpen || moreActive > 0;
  const toggleColumn = (kind: string) => {
    const shown = props.visibleColumnKinds.includes(kind);
    props.setVisibleColumnKinds(
      shown
        ? props.visibleColumnKinds.filter(value => value !== kind)
        : Array.from(new Set([...props.visibleColumnKinds, kind]))
    );
  };
  const allColumnsShown = props.directoryColumns.every(([, kind]) => props.visibleColumnKinds.includes(kind));
  return (
    <div className="directory-head">
      <div className="directory-title-row">
        {/* The system's name is already in the bar above, so the heading names the list instead. */}
        <h2>{props.title ? 'User Directory' : 'No Information System Set Up'}</h2>
        {/* Organization Contacts is one click away for every session, including read-only ones. */}
        <div className="directory-actions">
          <button disabled={!props.hasSystem} onClick={props.onContacts}>
            Organization Contacts
          </button>
          {props.canWrite && (
            <>
              <button disabled={!props.hasSystem || !props.hasUsers} onClick={props.onSnapshot}>
                Share with Organizations
              </button>
              <button disabled={!props.hasSystem || !props.hasVisibleUsers} onClick={props.onExport}>
                Export CSV
              </button>
              <button className="add-user-button" disabled={!props.hasSystem} onClick={props.onAdd}>
                + Add User
              </button>
            </>
          )}
        </div>
      </div>
      <div className="quick-views" role="group" aria-label="Quick Views">
        <span>Quick Views</span>
        {quickViews.map(view => (
          <button
            key={view.label}
            type="button"
            disabled={!props.hasSystem}
            aria-pressed={activeCount === (view.activeOnly ? 2 : 1) && view.matches(props)}
            onClick={() => {
              props.onReset();
              view.apply(props);
            }}
          >
            {view.label}
          </button>
        ))}
        <button type="button" className="reset-filters" disabled={!anyActive} onClick={props.onReset}>
          Reset Filters
        </button>
      </div>
      <div className="filters">
        <input
          aria-label="Search User Directory"
          className={on(!!props.query.trim())}
          placeholder="Search name, username, email, or organization…"
          value={props.query}
          onChange={change(props.setQuery)}
        />
        <select
          aria-label="User Compliance Filter"
          className={on(props.complianceFilter !== complianceFilterAll)}
          value={props.complianceFilter}
          onChange={change(props.setComplianceFilter)}
        >
          {complianceFilterChoices.map(value => (
            <option key={value} value={value}>
              {value === complianceFilterAll ? 'Any Compliance' : value}
            </option>
          ))}
        </select>
        <select
          aria-label="Compliance Status Filter"
          className={on(props.statusFilter !== 'All statuses')}
          value={props.statusFilter}
          onChange={choose(statusFilters, props.setStatusFilter)}
        >
          <option value="All statuses">All Statuses</option>
          <option>Missing</option>
          <option>Due Within 30 Days</option>
          <option>Overdue</option>
          <option>Current</option>
        </select>
        <select
          aria-label="Organization Filter"
          className={on(props.organizationFilter !== 'All organizations')}
          value={props.organizationFilter}
          onChange={change(props.setOrganizationFilter)}
        >
          <option value="All organizations">All Organizations</option>
          {props.organizations.map(value => (
            <option key={value}>{value}</option>
          ))}
        </select>
        <button
          type="button"
          className={on(moreActive > 0)}
          aria-expanded={showMore}
          aria-controls="more-directory-filters"
          disabled={moreActive > 0}
          title={moreActive > 0 ? 'Clear these filters or choose Reset Filters to hide them.' : undefined}
          aria-describedby={moreActive > 0 ? 'more-filters-reason' : undefined}
          onClick={() => setMoreOpen(value => !value)}
        >
          {showMore ? 'Fewer Filters' : 'More Filters'}
          {moreActive > 0 ? ` (${moreActive} Set)` : ''}
        </button>
      </div>
      {showMore && (
        <div className="filters more-filters" id="more-directory-filters">
          <select
            aria-label="User Status Filter"
            className={on(props.accountFilter !== defaultAccountFilter)}
            value={props.accountFilter}
            onChange={choose(accountFilters, props.setAccountFilter)}
          >
            <option value="Active and In Progress">Active and In Progress</option>
            <option value="Active users only">Active Users Only</option>
            <option value="In Progress users">In Progress Users</option>
            <option value="Disabled users">Disabled Users</option>
            <option value="All users">All Users</option>
          </select>
          <select
            aria-label="Document Filter"
            className={on(props.artifactFilter !== 'All artifacts')}
            value={props.artifactFilter}
            onChange={choose(artifactFilters, props.setArtifactFilter)}
          >
            <option value="All artifacts">All Documents</option>
            {props.artifactKinds.map(value => (
              <option key={value}>{value}</option>
            ))}
          </select>
          <select
            aria-label="Role Filter"
            className={on(props.roleFilter !== 'All roles')}
            value={props.roleFilter}
            onChange={event => {
              const value = event.target.value;
              if (isOneOf(roleFilters, value)) props.setRoleFilter(value);
              if (value === 'General') props.setPrivilegedTypeFilter('All privileged user types');
              props.onFiltersChanged();
            }}
          >
            <option value="All roles">All Roles</option>
            <option>General</option>
            <option>Privileged</option>
          </select>
          {props.roleFilter !== 'General' && (
            <select
              aria-label="Privileged User Type Filter"
              className={on(props.privilegedTypeFilter !== 'All privileged user types')}
              value={props.privilegedTypeFilter}
              onChange={change(props.setPrivilegedTypeFilter)}
            >
              <option value="All privileged user types">All Privileged Types</option>
              {props.privilegedTypes.map(value => (
                <option key={value}>{value}</option>
              ))}
            </select>
          )}
          <select
            aria-label="SAAR Status Filter"
            className={on(props.saarFilter !== 'All SAAR statuses')}
            value={props.saarFilter}
            onChange={choose(saarFilters, props.setSaarFilter)}
          >
            <option value="All SAAR statuses">All SAAR Statuses</option>
            <option value="SAAR missing">SAAR Missing</option>
            <option value="SAAR present">SAAR Present</option>
            <option value="SAAR in progress">SAAR In Progress</option>
          </select>
          <select
            aria-label="Official Email Filter"
            className={on(props.emailFilter !== 'All email statuses')}
            value={props.emailFilter}
            onChange={choose(emailFilters, props.setEmailFilter)}
          >
            <option value="All email statuses">All Email Statuses</option>
            <option value="Official Email missing">Official Email Missing</option>
            <option value="Official Email present">Official Email Present</option>
          </select>
          <select
            aria-label="Affiliated Organization Filter"
            className={on(props.affiliationFilter !== 'All affiliated organizations')}
            value={props.affiliationFilter}
            onChange={change(props.setAffiliationFilter)}
          >
            <option value="All affiliated organizations">All Affiliations</option>
            {props.affiliatedOrganizations.map(value => (
              <option key={value}>{value}</option>
            ))}
          </select>
        </div>
      )}
      {/* Shown on screen as well as in the tooltip, because a disabled button cannot be reached by keyboard. */}
      {moreActive > 0 && (
        <p className="hint more-filters-reason" id="more-filters-reason">
          Clear these filters or choose Reset Filters to hide them.
        </p>
      )}
      <div className="directory-subbar">
        <div className="column-chips" role="group" aria-label="Document Columns">
          <span>Columns</span>
          {props.directoryColumns.map(([label, kind]) => (
            <button
              key={kind}
              type="button"
              aria-pressed={props.visibleColumnKinds.includes(kind)}
              onClick={() => toggleColumn(kind)}
            >
              {label}
            </button>
          ))}
          {!allColumnsShown && (
            <button
              type="button"
              className="show-all"
              onClick={() => props.setVisibleColumnKinds(props.directoryColumns.map(([, kind]) => kind))}
            >
              Show All
            </button>
          )}
        </div>
      </div>
    </div>
  );
}
