/**
 * What the launcher answered to the file moves that record changes queued. A move counts as open from its request until
 * an answer says that nothing in the system folder changed. A move that ended in an error, or that the page gave up on
 * after its time limit, stays open: the launcher may have made it, or may still make it.
 */
export class MoveAnswers {
  private open = 0;
  /** Before the request, so a request whose answer never comes is counted. */
  asked(moves = 1) {
    this.open += moves;
  }
  /** The move waits for Commit, was cancelled, was not made, or is one of a file that only the local copy has. */
  answeredWithoutChange() {
    this.open--;
  }
  /** One of the files can have a new place in the system folder already, so the lines about them may not wait. */
  get movedAtOnce() {
    return this.open > 0;
  }
}
