import type {StorageVerificationResponse} from '../infrastructure/portable-contracts.ts';

export function verificationSessionNotice(result: StorageVerificationResponse) {
  return [
    result.workspaceRebased
      ? 'This computer’s protected changes that did not conflict were combined with the latest records in the system folder before Full Access opened.'
      : '',
    result.workspaceResumed && !result.workspaceRebased
      ? 'The protected local copy from the last Full Access session was resumed after verification.'
      : '',
    result.backupRecoveryWarning ?? ''
  ]
    .filter(Boolean)
    .join(' ');
}
