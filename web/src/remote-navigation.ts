import { useEffect, useState } from 'react';

export type RemotePage = 'join' | 'channel' | 'settings' | 'codex';

function panelFromPath(): 'settings' | 'codex' | null {
  const path = location.pathname.replace(/\/$/, '');
  return path === '/settings' ? 'settings' : path === '/codex' ? 'codex' : null;
}

export function useRemoteNavigation(joined: boolean) {
  const [panel, setPanel] = useState(panelFromPath);
  const page: RemotePage = panel ?? (joined ? 'channel' : 'join');

  useEffect(() => {
    function onPopState() { setPanel(panelFromPath()); }
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);

  useEffect(() => {
    const path = '/' + page;
    if (location.pathname !== path) history.replaceState(history.state, '', path);
  }, [page]);

  function toggle(next: 'settings' | 'codex') {
    if (panel !== next) {
      if (panel) history.replaceState(history.state, '', '/' + next);
      else history.pushState({ lochPanel: true }, '', '/' + next);
      setPanel(next);
    } else if (history.state?.lochPanel) {
      history.back();
    } else {
      setPanel(null);
    }
  }

  return { page, toggleSettings: () => toggle('settings'), toggleCodex: () => toggle('codex') };
}
