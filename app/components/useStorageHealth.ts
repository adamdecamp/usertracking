'use client';
import {useEffect, useState} from 'react';
import {startChecksNoticeTitle} from '../application/start-checks.ts';
import {noHealthYet, shownHealth, storageHealthActions} from '../application/storage-health.ts';
import {replaceNotice} from './NotificationCenter';

/** The storage health line and the start-up checks behind it (application/storage-health.ts). */
export function useStorageHealth(fullAccess: boolean) {
  const [state, change] = useState(noHealthYet),
    [actions] = useState(() =>
      storageHealthActions(change, message => replaceNotice(message, 'error', startChecksNoticeTitle))
    );
  useEffect(() => {
    if (!fullAccess) actions.startChecksEnded();
  }, [actions, fullAccess]);
  return {
    ...actions,
    /** What the actions wrote; the operator sees healthOf. */
    storageHealth: state.health,
    healthOf: (systemId: string) => shownHealth(state, systemId, fullAccess)
  };
}
