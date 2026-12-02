const key = 'loch:terminal';
let current: string | undefined;

export function terminalToken() {
  if (current) return current;
  try {
    const saved = localStorage.getItem(key);
    if (saved && /^[a-f0-9]{64}$/i.test(saved)) {
      current = saved;
      return current;
    }
  } catch { }

  if (typeof crypto === 'undefined' || !crypto.getRandomValues) return undefined;
  current = Array.from(crypto.getRandomValues(new Uint8Array(32)),
    byte => byte.toString(16).padStart(2, '0')).join('');
  try { localStorage.setItem(key, current); } catch { }
  return current;
}

export function registerBrowserTerminal() {
  const token = terminalToken();
  if (!token) return;
  void fetch('/device/v1/terminal', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ token, kind: 'browser' })
  }).catch(() => {});
}
