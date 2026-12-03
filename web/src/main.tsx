import { useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { AlertDialog } from '@astryxdesign/core/AlertDialog';
import { Badge } from '@astryxdesign/core/Badge';
import { Button } from '@astryxdesign/core/Button';
import { Card } from '@astryxdesign/core/Card';
import { Slider } from '@astryxdesign/core/Slider';
import { InternationalizationProvider } from '@astryxdesign/core/i18n';
import zhCN from '@astryxdesign/core/locales/zh-CN.generated.js';
import { Theme } from '@astryxdesign/core/theme';
import { neutralTheme } from '@astryxdesign/theme-neutral/built';

import '@astryxdesign/core/reset.css';
import '@astryxdesign/core/astryx.css';
import '@astryxdesign/theme-neutral/theme.css';
import './styles.css';
import { CameraSharing, isCameraQuality, type CameraQuality, type CameraStatus } from './camera';
import { ChannelCamera, type ChannelConnection } from './channel-camera';
import { usePwaUpdate } from './pwa-update';
import { useRemoteNavigation } from './remote-navigation';
import { RemoteSettings, useAppearance, useDeviceName, type Appearance } from './remote-settings';
import { registerBrowserTerminal } from './terminal';
import { CodexChannelChat } from './codex-channel-chat';
import { AudioSharing, defaultSoundVolume, maxSoundVolume, type AudioKind, type AudioStatus } from './audio';
import { deletePairing, pairingPrefix, restorePairings, savePairing, storedPairing, type Pair } from './pairings';

type ConnectionState = '正在连接' | '已连接' | '已断开';
type MediaKind = 'camera' | AudioKind;

function MediaRow({ title, text, label, disabled, error, onClick }: {
  title: string; text: string; label: string; disabled?: boolean; error?: boolean; onClick: () => void;
}) {
  return <div className="media-row">
    <div className="media-copy"><h3>{title}</h3><p role={error ? 'alert' : 'status'}>{text}</p></div>
    <Button label={label} isDisabled={disabled} onClick={onClick} />
  </div>;
}

function App({ appearance, setAppearance }: {
  appearance: Appearance;
  setAppearance: (mode: Appearance) => void;
}) {
  useEffect(registerBrowserTerminal, []);
  const { updateReady, refreshing, error: refreshError, refresh, checkUpdate, checking, checkMessage } = usePwaUpdate();
  const [deviceName, setDeviceName] = useDeviceName();
  const [channel, setChannel] = useState<ChannelConnection>({ joining: false, sharing: false });
  const { page, toggleSettings, toggleCodex } = useRemoteNavigation(!!channel.number);
  const [confirmRefresh, setConfirmRefresh] = useState(false);
  const [status, setStatus] = useState('');
  const [records, setRecords] = useState(restorePairings);
  const pairs = records.filter(pair => !pair.revoking);
  const recordsRef = useRef(records);
  const [removing, setRemoving] = useState<Pair | null>(null);
  const [connectionState, setConnectionState] = useState<Record<string, ConnectionState>>({});
  const sockets = useRef(new Map<string, WebSocket>());
  const reconnectTimers = useRef(new Map<string, number>());
  const revocations = useRef(new Map<string, Promise<boolean>>());
  const checkingPaused = useRef(new Set<string>());
  const camera = useRef(new CameraSharing());
  const audio = useRef(new AudioSharing());
  const audioSessions = useRef(new Map<string, string>());
  const remoteHosts = useRef(new Set<string>());
  const soundStatsHosts = useRef(new Set<string>());
  const allowedSound = useRef(new Map<string, boolean>());
  const waitingForSound = useRef(new Map<string, number>());
  const lastMediaStates = useRef(new Map<string, Partial<Record<MediaKind, string>>>());
  const [soundPermissions, setSoundPermissions] = useState<Record<string, boolean | undefined>>({});
  const [audioStatus, setAudioStatus] = useState<Record<string, Partial<Record<AudioKind, AudioStatus>>>>({});
  const qualities = useRef(new Map<string, CameraQuality>());
  const diagnosticsHosts = useRef(new Set<string>());
  const [videoAvailable, setVideoAvailable] = useState<Record<string, boolean>>({});
  const [cameraStatus, setCameraStatus] = useState<Record<string, CameraStatus>>({});

  function showConnection(endpoint: string, state: ConnectionState) {
    setConnectionState(previous => ({ ...previous, [endpoint]: state }));
  }

  function clearConnection(endpoint: string) {
    window.clearTimeout(reconnectTimers.current.get(endpoint));
    reconnectTimers.current.delete(endpoint);
    const socket = sockets.current.get(endpoint);
    sockets.current.delete(endpoint);
    socket?.close();
    camera.current.stop(endpoint);
    audio.current.stop(endpoint);
    audioSessions.current.delete(endpoint);
    remoteHosts.current.delete(endpoint);
    soundStatsHosts.current.delete(endpoint);
    allowedSound.current.delete(endpoint);
    lastMediaStates.current.delete(endpoint);
    clearSoundWait(endpoint);
    qualities.current.delete(endpoint);
    diagnosticsHosts.current.delete(endpoint);
    setAudioStatus(previous => ({ ...previous, [endpoint]: {} }));
    setCameraStatus(previous => {
      const next = { ...previous };
      delete next[endpoint];
      return next;
    });
    setSoundPermissions(previous => ({ ...previous, [endpoint]: undefined }));
  }

  function rememberConnection(pair: Pair, paused: boolean, computerName?: string) {
    const current = findPairing(pair.origin);
    if (!current || current.token !== pair.token || current.revoking ||
        (Boolean(current.paused) === paused && (computerName === undefined || current.computerName === computerName))) return;
    try {
      const stored = storedPairing(pair.origin);
      if (!stored || stored.token !== pair.token || stored.revoking) return;
      const next = { ...stored, computerName: computerName ?? stored.computerName, paused };
      savePairing(next);
      applyRecord(pair.origin, next);
    } catch {
      setStatus('浏览器无法保存这次连接设置。');
    }
  }

  function findPairing(endpoint: string) {
    return recordsRef.current.find(item => item.origin === endpoint);
  }

  function applyRecord(endpoint: string, pair?: Pair) {
    const existing = recordsRef.current;
    const next = existing.some(item => item.origin === endpoint)
      ? existing.flatMap(item => item.origin === endpoint ? pair ? [pair] : [] : [item])
      : pair ? [...existing, pair] : existing;
    recordsRef.current = next;
    setRecords(next);
  }

  function setSoundPermission(pair: Pair, allowed: boolean) {
    const endpoint = pair.origin;
    const wasAllowed = allowedSound.current.get(endpoint);
    allowedSound.current.set(endpoint, allowed);
    setSoundPermissions(previous => ({ ...previous, [endpoint]: allowed }));
    if (allowed && waitingForSound.current.has(endpoint)) {
      clearSoundWait(endpoint);
      startAudio(pair, 'sound');
    } else if (!allowed && wasAllowed === true) {
      stopSound(pair, false);
    }
  }

  function forgetPairing(pair: Pair) {
    if (findPairing(pair.origin)?.token !== pair.token) return;
    clearConnection(pair.origin);
    showConnection(pair.origin, '已断开');
    applyRecord(pair.origin);
    try {
      deletePairing(pair);
    } catch {
      setStatus('浏览器无法清理这条本地配对记录。');
    }
  }

  function connect(pair: Pair) {
    clearConnection(pair.origin);

    const url = new URL('/device/v1/session', pair.origin);
    url.protocol = 'wss:';
    const socket = new WebSocket(url);
    sockets.current.set(pair.origin, socket);
    showConnection(pair.origin, '正在连接');
    const handshake = window.setTimeout(() => socket.close(), 8000);

    socket.addEventListener('open', () => socket.send(pair.token));
    socket.addEventListener('message', event => {
      if (sockets.current.get(pair.origin) !== socket) return;
      const message = JSON.parse(event.data);
      if ((message.type === 'ready' || message.type === 'camera-quality') && isCameraQuality(message.quality)) {
        qualities.current.set(pair.origin, message.quality);
        camera.current.setQuality(pair.origin, message.quality);
      }
      if (message.type === 'ready') {
        window.clearTimeout(handshake);
        if (message.videoStats === true) diagnosticsHosts.current.add(pair.origin);
        if (message.soundStats === true) soundStatsHosts.current.add(pair.origin);
        if (typeof message.audioSession === 'string') audioSessions.current.set(pair.origin, message.audioSession);
        if (message.remoteMedia === true) {
          remoteHosts.current.add(pair.origin);
          sendMedia(pair.origin, { type: 'media-ready' });
        }
        const computerName = typeof message.computerName === 'string'
          ? message.computerName.trim().slice(0, 64) || pair.computerName : pair.computerName;
        rememberConnection(pair, false, computerName);
        if (typeof message.soundAllowed === 'boolean') setSoundPermission(pair, message.soundAllowed);
        showConnection(pair.origin, '已连接');
        setVideoAvailable(previous => ({ ...previous, [pair.origin]: message.video === true }));
      } else if (message.type === 'sound-permission' && typeof message.allowed === 'boolean') {
        setSoundPermission(pair, message.allowed);
      } else if (message.type === 'media-control' && remoteHosts.current.has(pair.origin) &&
        typeof message.enabled === 'boolean') {
        if (message.kind === 'camera' || message.kind === 'voice' || message.kind === 'sound')
          controlFromComputer(pair, message.kind, message.enabled);
      } else if (message.type === 'media-failed' && message.kind === 'sound' && waitingForSound.current.has(pair.origin)) {
        clearSoundWait(pair.origin);
        updateAudio(pair.origin, 'sound', { active: false, text: '电脑声音开启失败，可重试。', error: true });
      } else if (message.type === 'pairing-removed') {
        forgetPairing(pair);
        setStatus('旧设备连接已移除。');
      } else if (message.type === 'device-disconnected') {
        disconnect(pair);
      } else if (message.type === 'video-answer') {
        void camera.current.answer(pair.origin, message.id, message.sdp);
      } else if (message.type === 'video-error') {
        camera.current.reject(pair.origin, message.id, message.message);
      }
    });
    socket.addEventListener('close', event => {
      window.clearTimeout(handshake);
      if (sockets.current.get(pair.origin) !== socket) return;
      if (event.code === 1008 && event.reason === 'Pairing required') {
        forgetPairing(pair);
        setStatus('旧设备连接已失效，可通过服务加入频道。');
        return;
      }
      clearConnection(pair.origin);
      showConnection(pair.origin, '已断开');
      reconnectTimers.current.set(pair.origin, window.setTimeout(() => {
        reconnectTimers.current.delete(pair.origin);
        const current = findPairing(pair.origin);
        if (current && !current.paused && !current.revoking && !sockets.current.has(current.origin)) connect(current);
      }, 3000));
    });
  }

  useEffect(() => {
    function resumeConnections() {
      for (const pair of recordsRef.current) {
        if (pair.revoking) void retryRemoval(pair);
        else if (pair.paused) void checkPausedPairing(pair);
        else if (!sockets.current.has(pair.origin)) connect(pair);
      }
    }
    function onStorage(event: StorageEvent) {
      if (event.storageArea !== localStorage) return;
      if (event.key === null) {
        for (const pair of recordsRef.current) clearConnection(pair.origin);
        recordsRef.current = [];
        setRecords([]);
        return;
      }
      if (!event.key.startsWith(pairingPrefix)) return;
      const endpoint = event.key.slice(pairingPrefix.length);
      const previous = findPairing(endpoint);
      const next = storedPairing(endpoint);
      if (next && next.origin !== endpoint) return;
      applyRecord(endpoint, next);
      if (!next || next.paused || next.revoking) {
        clearConnection(endpoint);
        showConnection(endpoint, '已断开');
        if (next?.revoking) void retryRemoval(next);
      } else if (!previous || previous.token !== next.token || previous.paused || previous.revoking) connect(next);
      else if (previous.soundVolume !== next.soundVolume)
        audio.current.setSoundVolume(endpoint, next.soundVolume ?? defaultSoundVolume);
    }
    function onVisible() {
      if (document.visibilityState === 'visible') resumeConnections();
    }
    resumeConnections();
    const pairingTimer = window.setInterval(() => {
      for (const pair of recordsRef.current) {
        if (pair.revoking) void retryRemoval(pair);
        else if (pair.paused) void checkPausedPairing(pair);
      }
    }, 5000);
    window.addEventListener('online', resumeConnections);
    window.addEventListener('storage', onStorage);
    document.addEventListener('visibilitychange', onVisible);
    function closeMenus(event: PointerEvent) {
      const target = event.target;
      if (!(target instanceof Node)) return;
      document.querySelectorAll<HTMLDetailsElement>('.connection-menu[open]').forEach(menu => {
        if (!menu.contains(target)) menu.open = false;
      });
    }
    document.addEventListener('pointerdown', closeMenus);
    return () => {
      window.clearInterval(pairingTimer);
      window.removeEventListener('online', resumeConnections);
      window.removeEventListener('storage', onStorage);
      document.removeEventListener('visibilitychange', onVisible);
      document.removeEventListener('pointerdown', closeMenus);
      camera.current.stopAll();
      audio.current.dispose();
      for (const endpoint of waitingForSound.current.keys()) clearSoundWait(endpoint);
      for (const timer of reconnectTimers.current.values()) window.clearTimeout(timer);
      reconnectTimers.current.clear();
      for (const socket of sockets.current.values()) socket.close();
      sockets.current.clear();
    };
  }, []);

  function toggleCamera(pair: Pair) {
    if (cameraStatus[pair.origin]?.active) {
      camera.current.stop(pair.origin, '摄像头共享已停止');
      return;
    }
    startCamera(pair);
  }

  function sendMedia(endpoint: string, signal: object) {
    const socket = sockets.current.get(endpoint);
    if (remoteHosts.current.has(endpoint) && socket?.readyState === WebSocket.OPEN)
      socket.send(JSON.stringify(signal));
  }

  function reportMedia(endpoint: string, kind: MediaKind, status: CameraStatus | AudioStatus) {
    if (!remoteHosts.current.has(endpoint)) return;
    const state = status.actionRequired ? 'actionrequired'
      : status.ready ? 'active' : status.active ? 'starting' : status.error ? 'failed' : 'idle';
    const current = lastMediaStates.current.get(endpoint);
    if (current?.[kind] === state) return;
    lastMediaStates.current.set(endpoint, { ...current, [kind]: state });
    sendMedia(endpoint, { type: 'media-state', kind, state });
  }

  function updateCamera(endpoint: string, status: CameraStatus) {
    setCameraStatus(previous => ({ ...previous, [endpoint]: status }));
    reportMedia(endpoint, 'camera', status);
  }

  function startCamera(pair: Pair) {
    const socket = sockets.current.get(pair.origin);
    if (socket) void camera.current.start(pair.origin, socket, qualities.current.get(pair.origin) ?? 'Standard',
      diagnosticsHosts.current.has(pair.origin),
      state => updateCamera(pair.origin, state));
  }

  function disconnect(pair: Pair) {
    clearConnection(pair.origin);
    rememberConnection(pair, true);
    showConnection(pair.origin, '已断开');
  }

  function reconnect(pair: Pair) {
    audio.current.prepare();
    rememberConnection(pair, false);
    connect(pair);
  }

  function authenticatedPairRequest(pair: Pair, operation: 'status' | 'remove') {
    return fetch(new URL(operation === 'status' ? '/device/v1/pair/status' : '/device/v1/pair', pair.origin), {
      method: operation === 'status' ? 'POST' : 'DELETE',
      headers: { Authorization: 'Bearer ' + pair.token }, signal: AbortSignal.timeout(5000)
    });
  }

  async function checkPausedPairing(pair: Pair) {
    if (checkingPaused.current.has(pair.token)) return;
    checkingPaused.current.add(pair.token);
    try {
      const response = await authenticatedPairRequest(pair, 'status');
      const current = findPairing(pair.origin);
      if (response.status === 401 && current?.token === pair.token && current.paused && !current.revoking) {
        forgetPairing(pair);
        setStatus('旧设备连接已失效，可通过服务加入频道。');
      }
    } catch {
      // Keep a disconnected pairing until the host confirms revocation.
    } finally {
      checkingPaused.current.delete(pair.token);
    }
  }

  function retryRemoval(pair: Pair): Promise<boolean> {
    const pending = revocations.current.get(pair.token);
    if (pending) return pending;
    const request = authenticatedPairRequest(pair, 'remove').then(response => {
      if (!response.ok && response.status !== 401) return false;
      const current = findPairing(pair.origin);
      if (current?.revoking && current.token === pair.token) {
        forgetPairing(pair);
        setStatus('旧设备连接已移除。');
      }
      return true;
    }).catch(() => false).finally(() => revocations.current.delete(pair.token));
    revocations.current.set(pair.token, request);
    return request;
  }

  function removePairing() {
    if (!removing || findPairing(removing.origin)?.token !== removing.token) {
      setRemoving(null);
      return;
    }
    const removal = { ...removing, revoking: true };
    try {
      savePairing(removal);
      clearConnection(removal.origin);
      showConnection(removal.origin, '已断开');
      applyRecord(removal.origin, removal);
      setStatus('');
      void retryRemoval(removal);
    } catch {
      setStatus('浏览器无法保存取消配对的操作，请检查网站数据设置后重试。');
    } finally {
      setRemoving(null);
    }
  }

  function toggleAudio(pair: Pair, kind: AudioKind) {
    const active = audioStatus[pair.origin]?.[kind]?.active === true;
    if (kind === 'sound') {
      if (active) stopSound(pair, true);
      else {
        audio.current.prepare();
        startSound(pair, true);
      }
    } else if (active) audio.current.stop(pair.origin, 'voice');
    else startAudio(pair, 'voice');
  }

  function updateAudio(endpoint: string, kind: AudioKind, status: AudioStatus) {
    setAudioStatus(previous => ({ ...previous, [endpoint]: { ...previous[endpoint], [kind]: status } }));
    reportMedia(endpoint, kind, status);
  }

  function startAudio(pair: Pair, kind: AudioKind) {
    const session = audioSessions.current.get(pair.origin);
    if (!session) return;
    void audio.current.start(pair.origin, pair.token, session, kind, status => updateAudio(pair.origin, kind, status), {
      volume: findPairing(pair.origin)?.soundVolume,
      onStats: stats => {
        if (soundStatsHosts.current.has(pair.origin))
          sendMedia(pair.origin, { type: 'sound-stats', stats });
      }
    });
  }

  function changeSoundVolume(pair: Pair, percent: number) {
    const active = findPairing(pair.origin);
    if (active?.token !== pair.token || active.revoking) return;
    audio.current.setSoundVolume(pair.origin, percent);
    try {
      const current = storedPairing(pair.origin);
      if (!current || current.token !== pair.token || current.revoking) return;
      const next = { ...current, soundVolume: percent };
      savePairing(next);
      applyRecord(pair.origin, next);
    } catch {
      applyRecord(pair.origin, { ...active, soundVolume: percent });
      setStatus('浏览器无法保存手机收听音量。');
    }
  }

  function clearSoundWait(endpoint: string) {
    window.clearTimeout(waitingForSound.current.get(endpoint));
    waitingForSound.current.delete(endpoint);
  }

  function startSound(pair: Pair, fromPhone: boolean) {
    const endpoint = pair.origin;
    if (allowedSound.current.get(endpoint) !== false) {
      startAudio(pair, 'sound');
      return;
    }
    if (!remoteHosts.current.has(endpoint) || waitingForSound.current.has(endpoint)) return;
    waitingForSound.current.set(endpoint, window.setTimeout(() => {
      clearSoundWait(endpoint);
      sendMedia(endpoint, { type: 'media-request', kind: 'sound', enabled: false });
      updateAudio(endpoint, 'sound', { active: false, text: '电脑未及时开启声音，可重试。', error: true });
    }, 8000));
    updateAudio(endpoint, 'sound', { active: true, text: '正在开启电脑声音…' });
    if (fromPhone) sendMedia(endpoint, { type: 'media-request', kind: 'sound', enabled: true });
  }

  function stopSound(pair: Pair, fromPhone: boolean) {
    const endpoint = pair.origin;
    clearSoundWait(endpoint);
    audio.current.stop(endpoint, 'sound');
    updateAudio(endpoint, 'sound', { active: false, text: '' });
    if (fromPhone) sendMedia(endpoint, { type: 'media-request', kind: 'sound', enabled: false });
  }

  function controlFromComputer(pair: Pair, kind: MediaKind, enabled: boolean) {
    const endpoint = pair.origin;
    if (enabled && document.visibilityState !== 'visible') {
      const status = { active: false, text: '电脑请求开启。在手机上点此功能继续。', actionRequired: true };
      if (kind === 'camera') updateCamera(endpoint, status);
      else updateAudio(endpoint, kind, status);
      return;
    }
    if (kind === 'camera') {
      if (enabled) startCamera(pair);
      else {
        camera.current.stop(endpoint);
        updateCamera(endpoint, { active: false, text: '摄像头共享已停止' });
      }
    } else if (kind === 'voice') {
      if (enabled) startAudio(pair, 'voice');
      else {
        audio.current.stop(endpoint, 'voice');
        updateAudio(endpoint, 'voice', { active: false, text: '麦克风共享已停止' });
      }
    } else if (enabled) startSound(pair, false);
    else stopSound(pair, false);
  }

  function requestRefresh() {
    const mediaActive = Object.values(cameraStatus).some(item => item.active) ||
      Object.values(audioStatus).some(state => Object.values(state).some(item => item.active));
    if (channel.joining || channel.number || mediaActive) setConfirmRefresh(true);
    else void refresh();
  }

  return <main className="remote-shell">
    <header className="page-top">
      <h1 className="page-brand"><img src="/loch-logo.png" alt="" width="28" height="28" />Loch</h1>
      <div className="remote-header-actions">
        <Button label="刷新" onClick={requestRefresh} isDisabled={refreshing} />
        <Button label={page === 'codex' ? channel.number ? '返回现场' : '返回加入页' : '频道消息'} onClick={toggleCodex} />
        {page !== 'codex' && <Button label={page !== 'settings' ? '设置' : channel.number ? '返回现场' : '返回加入页'} onClick={toggleSettings} />}
      </div>
    </header>
    {updateReady && <Card>
      <div className="update-banner card-content">
        <p role="status">Loch 有新版本可用。</p>
        <Button label="更新并刷新" onClick={requestRefresh} isDisabled={refreshing} />
      </div>
    </Card>}
    {refreshing && <p role="status">正在刷新…</p>}
    {refreshError && <p role="alert">{refreshError}</p>}
    <ChannelCamera camera={camera.current} page={page === 'codex' ? 'settings' : page} name={deviceName} onNameChange={setDeviceName}
      onConnectionChange={setChannel} />
    {page === 'codex' && <CodexChannelChat name={deviceName} preferred={channel.number} />}
    {page === 'settings' && <div className="remote-narrow">
      <RemoteSettings appearance={appearance} onAppearanceChange={setAppearance} name={deviceName}
        onNameChange={setDeviceName} connection={channel} checkUpdate={() => void checkUpdate()}
        checking={checking} checkMessage={updateReady ? '' : checkMessage} />
    </div>}
    {page === 'settings' && pairs.length > 0 && <section className="remote-narrow settings-legacy" aria-labelledby="legacy-heading">
      <h2 id="legacy-heading">已有设备连接</h2>
      <ul className="connections" aria-label="电脑连接">
      {pairs.map(item => {
        const state = connectionState[item.origin] ?? '已断开';
        const camera = cameraStatus[item.origin];
        const { voice, sound } = audioStatus[item.origin] ?? {};
        const soundAllowed = soundPermissions[item.origin];
        const soundVolume = item.soundVolume ?? defaultSoundVolume;
        const remote = remoteHosts.current.has(item.origin);
        return <li key={item.origin}><Card><section className="connection-card" aria-label={item.computerName ?? '电脑'}>
          <header className="connection">
            <div className="connection-identity">
              <div className="connection-title"><h2>{item.computerName ?? '电脑'}</h2><Badge label={state} /></div>
              <p>{item.origin}</p>
            </div>
            <details className="connection-menu" onKeyDown={event => {
              if (event.key === 'Escape' && event.currentTarget.open) {
                event.currentTarget.querySelector('summary')?.focus();
                event.currentTarget.open = false;
              }
            }}>
              <summary aria-label={`${item.computerName ?? '电脑'}的连接操作`}>⋯</summary>
              <div className="menu-actions" onClick={event => {
                const menu = event.currentTarget.parentElement as HTMLDetailsElement;
                menu.querySelector('summary')?.focus();
                menu.open = false;
              }}>
                {state !== '已断开' && <Button label="断开连接" onClick={() => disconnect(item)} />}
                <Button label="移除配对" onClick={() => setRemoving(item)} />
              </div>
            </details>
          </header>
          {state === '已断开' && <div className="connection-retry">
            <p>{item.paused ? '配对仍保留，可手动重连。' : '电脑恢复在线后会自动重连。'}</p>
            <Button label="重连" onClick={() => reconnect(item)} />
          </div>}
          {state === '已连接' && videoAvailable[item.origin] &&
            <MediaRow title="摄像头 · 发往电脑" text={camera?.text || '尚未共享'}
              label={camera?.active ? '停止共享摄像头' : '共享摄像头'} error={camera?.error}
              onClick={() => toggleCamera(item)} />}
          {state === '已连接' && audioSessions.current.has(item.origin) && <>
            <MediaRow title="麦克风 · 发往电脑" text={voice?.text || '尚未共享'}
              label={voice?.active ? '停止共享麦克风' : '共享麦克风'} error={voice?.error}
              onClick={() => toggleAudio(item, 'voice')} />
            <MediaRow title="声音 · 来自电脑"
              text={!remote && soundAllowed === false ? '等待电脑开启声音共享'
                : sound?.ready && soundVolume === 0 ? '手机收听已静音' : sound?.text || '可以开始收听'}
              label={sound?.active ? '停止收听' : '收听电脑声音'} disabled={!remote && soundAllowed === false}
              error={sound?.error} onClick={() => toggleAudio(item, 'sound')} />
            <div className="sound-volume">
              <Slider label="手机收听音量" value={soundVolume} min={0} max={maxSoundVolume} step={10}
                formatValue={value => `${value}%`} valueDisplay="text" width="100%"
                onChange={(value: number) => changeSoundVolume(item, value)} />
            </div>
          </>}
        </section></Card></li>;
      })}
      </ul>
    </section>}
    {status && <p role="alert">{status}</p>}
    {records.some(pair => pair.revoking) && <p role="status">已在手机上移除配对。电脑可连接时会同步撤销。</p>}
    <AlertDialog isOpen={confirmRefresh} onOpenChange={setConfirmRefresh}
      title={updateReady ? '更新并刷新？' : '刷新页面？'}
      description="刷新会断开当前频道，结束正在进行的共享和通话。可以在刷新后重新加入。"
      cancelLabel="取消" actionLabel={updateReady ? '更新并刷新' : '刷新'}
      onAction={() => { setConfirmRefresh(false); void refresh(); }}
      width="min(400px, calc(100vw - 32px))" />
    <AlertDialog isOpen={removing !== null} onOpenChange={open => { if (!open) setRemoving(null); }}
      title="移除配对？" description={`与 ${removing?.computerName ?? '这台电脑'} 的连接会结束。再次共享可通过服务加入频道。`}
      cancelLabel="取消" actionLabel="移除配对" onAction={removePairing}
      width="min(400px, calc(100vw - 32px))" />
  </main>;
}

function ThemedApp() {
  const [appearance, setAppearance] = useAppearance();
  if (location.pathname === '/codex' && new URLSearchParams(location.search).get('layout') === 'panel')
    return <Theme theme={neutralTheme} mode="system"><DesktopChannelPanel /></Theme>;
  return <Theme theme={neutralTheme} mode={appearance}>
    <App appearance={appearance} setAppearance={setAppearance} />
  </Theme>;
}

function notifyDesktopRoom(number: string) {
  const desktop = window as Window & { chrome?: { webview?: { postMessage: (message: object) => void } } };
  desktop.chrome?.webview?.postMessage({ type: 'loch-channel-selected', number });
}

function notifyDesktopRoster(number: string, people: string[], sessions: string[]) {
  const desktop = window as Window & { chrome?: { webview?: { postMessage: (message: object) => void } } };
  desktop.chrome?.webview?.postMessage({ type: 'loch-channel-roster', number, people, sessions });
}

function DesktopChannelPanel() {
  const preferred = new URLSearchParams(location.search).get('room') ?? undefined;
  useEffect(() => { registerBrowserTerminal(); }, []);
  return <main className="remote-shell desktop-chat-panel">
    <CodexChannelChat name="Loch 桌面" preferred={preferred} onRoomChange={notifyDesktopRoom}
      onRosterChange={notifyDesktopRoster} embedded />
  </main>;
}

createRoot(document.getElementById('root')!).render(
  <InternationalizationProvider locale="zh-CN" messages={{ 'zh-CN': zhCN }}>
    <ThemedApp />
  </InternationalizationProvider>
);
