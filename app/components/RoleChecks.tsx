const roles = ['General', 'Privileged'];

/**
 * Access Roles as two checkboxes. It replaced a multi-select list that needed Ctrl+click to choose both roles, and
 * reports the chosen roles in a fixed order.
 */
export function RoleChecks({
  value,
  onChange,
  legend = 'Access Roles'
}: {
  value: readonly string[];
  onChange: (roles: string[]) => void;
  legend?: string;
}) {
  return (
    <fieldset className="role-checks">
      <legend>{legend}</legend>
      {roles.map(role => (
        <label key={role}>
          <input
            type="checkbox"
            checked={value.includes(role)}
            onChange={event =>
              onChange(roles.filter(other => (other === role ? event.target.checked : value.includes(other))))
            }
          />
          {role}
        </label>
      ))}
    </fieldset>
  );
}
