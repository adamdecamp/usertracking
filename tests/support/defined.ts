/**
 * Test helpers for values a test expects to exist. Indexing an array or a record can yield undefined; a test that
 * reads a property of that value would fail with a TypeError anyway, so these fail first with a clear message.
 */

/** Returns the value, or throws when it is undefined. */
export function defined<T>(value: T | undefined, what = 'value'): T {
  if (value === undefined) throw new Error(`Expected ${what} to be defined.`);
  return value;
}

/** Returns the element at `index` (negative counts from the end), or throws when there is none. */
export function elementAt<T>(items: ArrayLike<T>, index: number): T {
  const position = index < 0 ? items.length + index : index;
  const value = items[position];
  if (position < 0 || position >= items.length || value === undefined)
    throw new Error(`Expected an element at index ${index} (length ${items.length}).`);
  return value;
}
