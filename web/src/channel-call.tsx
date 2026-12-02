import { useEffect, useRef, useState } from 'react';
import { Button } from '@astryxdesign/core/Button';
import { CallAudio } from './call-audio';

export type CallGrant = { id: string; key: string };
type Peer = { id: string; name: string };
type Call = { id: string; name: string; type: 'ringing' | 'incoming' | 'active' };
type Signal = { type: string; id?: string; name?: string; reason?: string; peers?: Peer[] };

const endMessages: Record<string, string> = {
  unavailable: '管理台暂时无法接听。', busy: '对方正在通话。', declined: '来电已拒绝。',
  timeout: '无人接听。', disconnected: '对方已断开。', cancelled: '呼叫已取消。'
};

export function ChannelCall({ grant, showWhenIdle, onActivityChange }: {
  grant: CallGrant;
  showWhenIdle: boolean;
  onActivityChange: (active: boolean) => void;
}) {
  const connection = useRef<WebSocket | null>(null);
  const media = useRef<CallAudio | null>(null);
  const [peers, setPeers] = useState<Peer[]>([]);
  const [chosen, setChosen] = useState('');
  const [call, setCall] = useState<Call>();
  const [waiting, setWaiting] = useState(false);
  const [muted, setMuted] = useState(false);
  const [notice, setNotice] = useState('');

  const inProgress = !!call || waiting;
  useEffect(() => onActivityChange(inProgress), [inProgress, onActivityChange]);

  function stopAudio() {
    media.current?.stop();
    media.current = null;
  }

  useEffect(() => {
    let closed = false;
    let reconnect: number | undefined;
    function open() {
      const url = new URL('/device/v1/call', location.href);
      url.protocol = 'wss:';
      const socket = new WebSocket(url);
      connection.current = socket;
      socket.binaryType = 'arraybuffer';
      socket.onopen = () => { if (!closed) socket.send(JSON.stringify(grant)); };
      socket.onmessage = event => {
        if (closed || connection.current !== socket) return;
        if (event.data instanceof ArrayBuffer) {
          media.current?.receive(event.data);
          return;
        }
        const signal: Signal = JSON.parse(event.data);
        if (signal.type === 'ready') setNotice('');
        if (signal.type === 'peers') setPeers(signal.peers ?? []);
        if (signal.type === 'ended') {
          stopAudio();
          setCall(undefined);
          setWaiting(false);
          setMuted(false);
          setNotice(previous => endMessages[signal.reason ?? ''] || previous || '通话已结束。');
        }
        if (signal.id && signal.name && (signal.type === 'ringing' || signal.type === 'incoming' || signal.type === 'active')) {
          const id = signal.id;
          setCall({ id, name: signal.name, type: signal.type });
          setWaiting(false);
          setNotice('');
          if (signal.type === 'active' && media.current) {
            const audio = media.current;
            function fail(error?: unknown) {
              if (media.current !== audio) return;
              stopAudio();
              setNotice(error instanceof DOMException && error.name === 'NotAllowedError'
                ? '请允许 Loch 使用麦克风后重试。' : '无法使用通话音频，请检查麦克风后重试。');
              if (socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ type: 'end', id }));
            }
            void audio.start(socket, id, fail).catch(fail);
          }
        }
      };
      socket.onclose = () => {
        if (closed || connection.current !== socket) return;
        connection.current = null;
        stopAudio();
        setPeers([]);
        setCall(undefined);
        setWaiting(false);
        setMuted(false);
        setNotice('通话连接已断开，正在重连。');
        reconnect = window.setTimeout(open, 1500);
      };
    }
    open();
    return () => {
      closed = true;
      window.clearTimeout(reconnect);
      stopAudio();
      connection.current?.close();
      connection.current = null;
    };
  }, [grant]);

  const target = peers.find(peer => peer.id === chosen) ?? peers[0];

  function start(type: 'dial' | 'accept') {
    const socket = connection.current;
    if (waiting || !socket || socket.readyState !== WebSocket.OPEN) return;
    try {
      media.current ??= new CallAudio();
      setWaiting(true);
      setNotice('');
      socket.send(JSON.stringify(type === 'dial' ? { type, target: target?.id } : { type, id: call?.id }));
    } catch {
      stopAudio();
      setWaiting(false);
      setNotice('当前浏览器无法开启通话音频。');
    }
  }

  function end() {
    stopAudio();
    if (connection.current?.readyState === WebSocket.OPEN)
      connection.current.send(JSON.stringify({ type: 'end', id: call?.id }));
  }

  function mute() {
    media.current?.setMuted(!muted);
    setMuted(!muted);
  }

  if (!showWhenIdle && !inProgress) return null;
  return <section className="channel-call" aria-label="语音通话">
    <h3>语音通话</h3>
    <p role="status">{call ? `${call.name} · ${call.type === 'incoming' ? '来电' :
      call.type === 'ringing' ? '等待接听' : muted ? '通话中 · 麦克风已静音' : '通话中'}`
      : waiting ? '正在连接…' : notice || (target ? `管理台 · ${target.name}` : '暂无在线管理台')}</p>
    <div className="form-actions">
      {!call && peers.length > 1 && <label>管理台 <select value={target?.id} onChange={event => setChosen(event.target.value)}>
        {peers.map(peer => <option key={peer.id} value={peer.id}>{peer.name}</option>)}
      </select></label>}
      {!call && <Button label="呼叫管理台" onClick={() => start('dial')} isDisabled={!target || waiting} />}
      {call?.type === 'incoming' && <Button label="接听" onClick={() => start('accept')} isDisabled={waiting} />}
      {call?.type === 'active' && <Button label={muted ? '打开麦克风' : '静音麦克风'} onClick={mute} />}
      {call && <Button label={call.type === 'incoming' ? '拒绝' : call.type === 'ringing' ? '取消呼叫' : '挂断'} onClick={end} />}
    </div>
  </section>;
}
