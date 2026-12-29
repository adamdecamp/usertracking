import {oneLineText} from '../error-utils.ts';

const reworkNameRefusedPrefix = 'REWORK file name not accepted: ';

/** Why a REWORK-marked file that Sync read was not filed. `namePassesGate` is the filename gate on the unmarked name. */
export function reworkNotFiledReason(namePassesGate: boolean) {
  return namePassesGate
    ? 'REWORK correction not filed: The corrected evidence keeps its REWORK marker because it could not be filed during this Sync.'
    : `${reworkNameRefusedPrefix}the file keeps its REWORK marker and is not recorded, because the name after the marker does not pass the file name check. A name that passes has the form Last_First_(ORG)_Document_DDMMMYYYY, with a document type the app recognises and a date that is not in the future.`;
}

/** Whether a rejection is a REWORK file refused for its name alone. */
export function reworkNameOnlyRejection(reason: string) {
  return reason.startsWith(reworkNameRefusedPrefix);
}

/**
 * Why a listed file with no usable path is rejected. The launcher leaves the path out for one kind of file and says why:
 * another file that has the name of a file move that waits for Commit. Its path means the waiting file to every read and
 * action, so the row must not offer one.
 */
export function unusablePathReason(path: string, error: string | undefined) {
  return (!path && oneLineText(error ?? '')) || 'The evidence path is invalid or too long.';
}
