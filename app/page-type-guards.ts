// Type guards and lookups page.tsx uses in place of type assertions. They import nothing, so node tests can load them.

/** A non-null, non-array object, read as a record of unknown values. */
export function isObjectRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/**
 * Reads the parsed directory preferences saved in localStorage. JSON `null` returns null: reading a preference from
 * it throws, so none applies. An object is returned as it is. Any other JSON value (a number, a string, a boolean,
 * an array) has none of the preference properties, so it reads as an empty record and every preference falls back to
 * its default.
 */
export function storedDirectoryPreferences(parsed: unknown): Record<string, unknown> | null {
  if (parsed === null) return null;
  return isObjectRecord(parsed) ? parsed : {};
}

/**
 * The reason a `tracker-shutdown-request` event carries, or 'idle'. The portable host sends
 * `new CustomEvent('tracker-shutdown-request', {detail: {reason}})` with a string reason.
 */
export function shutdownRequestReason(event: Event): string {
  const detail: unknown = 'detail' in event ? event.detail : undefined;
  return (isObjectRecord(detail) && typeof detail.reason === 'string' && detail.reason) || 'idle';
}

/** A directory entry that is a file. FileSystemHandle is not a union, so `kind` alone does not narrow it. */
export function isFileHandle(handle: FileSystemHandle): handle is FileSystemFileHandle {
  return handle.kind === 'file';
}

/** A directory entry that is a folder. */
export function isDirectoryHandle(handle: FileSystemHandle): handle is FileSystemDirectoryHandle {
  return handle.kind === 'directory';
}

/**
 * The value stored for a key that the caller has already checked is present. Throws if it is missing, which only a
 * caller bug can cause. For maps whose values are never undefined.
 */
export function requiredMapValue<K, V>(map: ReadonlyMap<K, V>, key: K, description: string): V {
  const value = map.get(key);
  if (value === undefined) throw new Error(`${description} is missing.`);
  return value;
}
