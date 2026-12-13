/**
 * Every user change record's description must be one line of at most 500 characters. The browser drops a longer
 * change from the record's history when it reads the database, and the launcher refuses to save the database at all.
 */
export const changeDescriptionLimit = 500;

/** The description to store: one line, cut to the limit with a closing ellipsis when operator text makes it longer. */
export function changeDescription(value: string) {
  const line = value
    .replace(/[\r\n\u0000-\u001f\u007f]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();
  return line.length <= changeDescriptionLimit ? line : `${line.slice(0, changeDescriptionLimit - 1).trimEnd()}…`;
}
