import { useEffect, useState } from 'react';

export type RemotePage = 'join' | 'channel' | 'settings';

function isSettingsPath() {
  return location.pathname.replace(/\/$/, '') === '/settings';
}

export function useRemoteNavigation(joined: boolean) {
  const [settingsOpen, setSettingsOpen] = useState(isSettingsPath);
  const page: RemotePage = settingsOpen ? 'settings' : joined ? 'channel' : 'join';

  useEffect(() => {
    function onPopState() { setSettingsOpen(isSettingsPath()); }
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);

  useEffect(() => {
    const path = '/' + page;
    if (location.pathname !== path) history.replaceState(history.state, '', path);
  }, [page]);

  function toggleSettings() {
    if (!settingsOpen) {
      history.pushState({ lochSettings: true }, '', '/settings');
      setSettingsOpen(true);
    } else if (history.state?.lochSettings) {
      history.back();
    } else {
      setSettingsOpen(false);
    }
  }

  return { page, toggleSettings };
}
