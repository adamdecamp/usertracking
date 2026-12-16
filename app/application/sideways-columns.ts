/** How many columns end past the right edge of a table's scroll area (a column cut off partway counts). */
export const columnsPastEdge = (edge: number, columnRights: readonly number[]) =>
  columnRights.filter(right => right > edge + 1).length;
