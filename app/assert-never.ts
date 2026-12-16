/**
 * Ends an exhaustive switch or if-chain over a closed union. The compiler rejects the call when a case is missing;
 * at run time it is reached only if a value bypassed the types, and then it fails loudly instead of guessing.
 */
export function assertNever(value: never): never {
  throw new Error(`Unexpected value: ${String(value)}`);
}
