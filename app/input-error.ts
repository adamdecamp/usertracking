/**
 * A problem with what the operator entered, such as a missing name or an invalid email. It is shown so it can be
 * corrected, but it is not an operational failure: it is not written to the error report or the audit log.
 */
export class InputError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'InputError';
  }
}
