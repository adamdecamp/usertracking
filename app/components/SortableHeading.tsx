import type {DirectorySort} from '../application/directory-sort';

/**
 * A User Directory column heading that sorts the list. The heading's button sorts by the column; pressing it again
 * reverses the order. aria-sort tells a screen reader which column the list is sorted by and which way.
 */
export function SortableHeading({
  column,
  label,
  sort,
  onSort
}: {
  column: string;
  label: string;
  sort: DirectorySort;
  onSort: (column: string) => void;
}) {
  const active = sort.column === column;
  return (
    <th scope="col" aria-sort={active ? sort.direction : undefined}>
      <button type="button" className="sort-heading" onClick={() => onSort(column)}>
        {label}
        <span className={active ? 'sort-arrow active' : 'sort-arrow'} aria-hidden="true">
          {active ? (sort.direction === 'ascending' ? '▲' : '▼') : '↕'}
        </span>
      </button>
    </th>
  );
}
