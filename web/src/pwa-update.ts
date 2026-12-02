import { useEffect, useRef, useState } from 'react';

function pendingUpdate(registration: ServiceWorkerRegistration) {
  if (registration.waiting || !registration.installing)
    return Promise.resolve(registration.waiting);

  const installing = registration.installing;
  return new Promise<ServiceWorker | null>(resolve => {
    const done = () => {
      window.clearTimeout(timeout);
      installing.removeEventListener('statechange', changed);
      resolve(registration.waiting);
    };
    const changed = () => {
      if (installing.state === 'installed' || installing.state === 'activated' || installing.state === 'redundant')
        done();
    };
    const timeout = window.setTimeout(done, 5000);
    installing.addEventListener('statechange', changed);
    changed();
  });
}

export function usePwaUpdate() {
  const [updateReady, setUpdateReady] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [checking, setChecking] = useState(false);
  const [checkMessage, setCheckMessage] = useState('');
  const [error, setError] = useState('');
  const registration = useRef<ServiceWorkerRegistration | undefined>(undefined);
  const activationTimeout = useRef<number | undefined>(undefined);

  useEffect(() => {
    if (!('serviceWorker' in navigator)) return;
    const workers = navigator.serviceWorker;
    let controller = workers.controller;
    let controllerChanged = false;
    let alive = true;
    let installing: ServiceWorker | null = null;
    const synchronize = () => {
      if (alive) setUpdateReady(controllerChanged || !!registration.current?.waiting);
    };
    const observeInstall = () => {
      installing?.removeEventListener('statechange', synchronize);
      installing = registration.current?.installing ?? null;
      installing?.addEventListener('statechange', synchronize);
      synchronize();
    };
    const observeController = () => {
      if (activationTimeout.current !== undefined) {
        window.clearTimeout(activationTimeout.current);
        activationTimeout.current = undefined;
        window.location.reload();
        return;
      }
      controllerChanged ||= !!controller && !!workers.controller && controller !== workers.controller;
      controller = workers.controller;
      synchronize();
    };
    const check = () => {
      if (document.visibilityState === 'visible' && navigator.onLine)
        void registration.current?.update().then(synchronize, () => {});
    };

    workers.addEventListener('controllerchange', observeController);
    document.addEventListener('visibilitychange', check);
    window.addEventListener('online', check);
    window.addEventListener('pageshow', check);
    const interval = window.setInterval(check, 60_000);
    void workers.register('/sw.js', { updateViaCache: 'none' }).then(result => {
      if (!alive) return;
      registration.current = result;
      result.addEventListener('updatefound', observeInstall);
      observeInstall();
      check();
    }, () => {});

    return () => {
      alive = false;
      registration.current?.removeEventListener('updatefound', observeInstall);
      installing?.removeEventListener('statechange', synchronize);
      workers.removeEventListener('controllerchange', observeController);
      document.removeEventListener('visibilitychange', check);
      window.removeEventListener('online', check);
      window.removeEventListener('pageshow', check);
      window.clearInterval(interval);
      window.clearTimeout(activationTimeout.current);
    };
  }, []);

  async function checkUpdate() {
    if (checking) return;
    const current = registration.current;
    if (!current || !navigator.onLine) {
      setCheckMessage('暂时无法检查更新，请确认服务可连接。');
      return;
    }
    setChecking(true);
    setCheckMessage('');
    try {
      await current.update();
      setCheckMessage(await pendingUpdate(current) ? '' : '当前已是最新版本。');
    } catch {
      setCheckMessage('暂时无法检查更新，请确认服务可连接。');
    } finally {
      setChecking(false);
    }
  }

  async function refresh() {
    if (refreshing) return;
    setRefreshing(true);
    setError('');
    const current = registration.current;
    if (current && navigator.onLine && !current.waiting) {
      try { await current.update(); } catch { }
    }
    const waiting = current ? await pendingUpdate(current) : null;
    if (!waiting || !navigator.serviceWorker.controller) {
      window.location.reload();
      return;
    }
    const reportFailure = () => {
      window.clearTimeout(activationTimeout.current);
      activationTimeout.current = undefined;
      setRefreshing(false);
      setError('更新暂未生效，请重试。');
    };
    activationTimeout.current = window.setTimeout(reportFailure, 8000);
    try { waiting.postMessage('activate-loch-update'); }
    catch { reportFailure(); }
  }

  return { updateReady, refreshing, error, refresh, checkUpdate, checking, checkMessage };
}
