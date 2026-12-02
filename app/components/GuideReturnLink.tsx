'use client';
import {useState} from 'react';

/**
 * The User Guide opens in its own tab from the app. Returning closes that tab instead of loading a second copy of the
 * app there, which would share the launcher's access mode and editor lease with the first. If the browser will not let
 * the page close its tab, it says to close the tab instead.
 */
export function GuideReturnLink({appName}: {appName: string}) {
  const [closeHint, setCloseHint] = useState(false);
  if (closeHint) return <span>Close this tab to return to {appName}.</span>;
  return (
    // eslint-disable-next-line @next/next/no-html-link-for-pages -- the portable build has no Next router; this is a plain page link.
    <a
      href="/"
      onClick={event => {
        if (window.history.length > 1) return;
        event.preventDefault();
        window.close();
        window.setTimeout(() => {
          if (!window.closed) setCloseHint(true);
        }, 200);
      }}
    >
      ← Return to {appName}
    </a>
  );
}
