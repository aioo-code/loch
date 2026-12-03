import { useEffect, useRef, useState, type FormEvent } from 'react';
import { AlertDialog } from '@astryxdesign/core/AlertDialog';
import { Button } from '@astryxdesign/core/Button';
import { Card } from '@astryxdesign/core/Card';
import { Dialog } from '@astryxdesign/core/Dialog';
import { TextInput } from '@astryxdesign/core/TextInput';
import { CameraSharing, type CameraFacing, type CameraStatus } from './camera';
import { ChannelCall, type CallGrant } from './channel-call';
import type { RemotePage } from './remote-navigation';
import { terminalToken } from './terminal';

type Session = { socket: WebSocket; key: string };
type ChannelSignal = {
  type?: string; id?: string; sdp?: string; message?: string; video?: boolean;
  memberId?: string; callKey?: string;
};

export type ChannelConnection = { joining: boolean; number?: string; sharing: boolean };

function readNumber() {
  try { return sessionStorage.getItem('loch:channel-number')?.slice(0, 12) ?? ''; }
  catch { return ''; }
}

function CameraPreview({ stream }: { stream?: MediaStream }) {
  return <div className="remote-preview">
    {stream ? <video aria-label="本机摄像头预览" autoPlay playsInline muted
      ref={video => { if (video && video.srcObject !== stream) video.srcObject = stream; }} />
      : <span className="remote-secondary">镜头未开启</span>}
  </div>;
}

export function ChannelCamera({ camera, page, name, onNameChange, onConnectionChange }: {
  camera: CameraSharing;
  page: Exclude<RemotePage, 'codex'>;
  name: string;
  onNameChange: (name: string) => void;
  onConnectionChange: (connection: ChannelConnection) => void;
}) {
  const [number, setNumber] = useState(readNumber);
  const [joining, setJoining] = useState(false);
  const [channel, setChannel] = useState<{ number: string; name: string }>();
  const [callGrant, setCallGrant] = useState<CallGrant>();
  const [callActive, setCallActive] = useState(false);
  const [videoAvailable, setVideoAvailable] = useState(false);
  const [error, setError] = useState('');
  const [status, setStatus] = useState<CameraStatus>();
  const [preview, setPreview] = useState<MediaStream>();
  const [facing, setFacing] = useState<CameraFacing>('environment');
  const [switching, setSwitching] = useState(false);
  const [enlarged, setEnlarged] = useState(false);
  const [confirmLeave, setConfirmLeave] = useState(false);
  const session = useRef<Session | null>(null);

  useEffect(() => {
    try { sessionStorage.setItem('loch:channel-number', number); } catch { }
  }, [number]);

  useEffect(() => onConnectionChange({ joining, number: channel?.number, sharing: status?.ready === true }),
    [joining, channel, status?.ready, onConnectionChange]);

  useEffect(() => () => {
    const current = session.current;
    session.current = null;
    if (current) {
      camera.stop(current.key);
      current.socket.close();
    }
  }, [camera]);

  function leave() {
    const current = session.current;
    session.current = null;
    if (current) {
      camera.stop(current.key);
      current.socket.close();
    }
    setJoining(false);
    setChannel(undefined);
    setCallGrant(undefined);
    setCallActive(false);
    setStatus(undefined);
    setPreview(undefined);
    setEnlarged(false);
    setConfirmLeave(false);
    setError('');
  }

  function join(event: FormEvent) {
    event.preventDefault();
    if (session.current) return;
    const entered = number.trim();
    if (!/^[0-9]{1,12}$/.test(entered)) {
      setError('请输入 1 至 12 位数字作为频道号。');
      return;
    }
    const deviceName = name.trim();
    if (!deviceName || deviceName.length > 48) {
      setError('请输入 1 至 48 个字符的设备名称。');
      return;
    }

    const url = new URL('/device/v1/channel', location.href);
    url.protocol = 'wss:';
    const socket = new WebSocket(url);
    const current = { socket, key: 'channel:' + entered };
    session.current = current;
    setJoining(true);
    setError('');
    socket.onopen = () => {
      if (session.current === current) socket.send(JSON.stringify({ number: entered, name: deviceName, terminalToken: terminalToken() }));
    };
    socket.onmessage = event => {
      if (session.current !== current) return;
      const signal: ChannelSignal = JSON.parse(event.data);
      if (signal.type === 'ready') {
        setJoining(false);
        setChannel({ number: entered, name: deviceName });
        if (signal.memberId && signal.callKey) setCallGrant({ id: signal.memberId, key: signal.callKey });
        setVideoAvailable(signal.video === true);
      } else if (signal.type === 'video-answer' && signal.id && signal.sdp) {
        void camera.answer(current.key, signal.id, signal.sdp);
      } else if (signal.type === 'video-error' && signal.id) {
        camera.reject(current.key, signal.id, signal.message ?? '无法共享摄像头。');
      }
    };
    socket.onclose = () => {
      if (session.current !== current) return;
      leave();
      setError('频道连接已断开，可以重新加入。');
    };
  }

  function startCamera(current: Session, selected: CameraFacing) {
    void camera.start(current.key, current.socket, 'Standard', true, next => {
      setStatus(next);
      if (!next.active) {
        setPreview(undefined);
        setEnlarged(false);
      }
    }, { facing: selected, onStream: setPreview });
  }

  function toggleCamera() {
    const current = session.current;
    if (!current) return;
    if (status?.active) camera.stop(current.key);
    else startCamera(current, facing);
  }

  const actualFacing = preview?.getVideoTracks()[0]?.getSettings().facingMode;
  const displayedFacing = actualFacing === 'user' || actualFacing === 'environment' ? actualFacing : facing;

  async function switchCamera() {
    const current = session.current;
    if (!current || switching || !camera.canSwitchCamera(current.key)) return;
    const next = displayedFacing === 'environment' ? 'user' : 'environment';
    setFacing(next);
    if (!status?.active) return;
    setSwitching(true);
    try {
      await camera.stop(current.key);
      if (session.current === current) startCamera(current, next);
    } finally {
      setSwitching(false);
    }
  }

  if (!channel && page === 'settings') return null;
  if (!channel) return <div className="remote-narrow">
    <Card><section className="card-content remote-join" aria-labelledby="join-heading">
      <div><h2 id="join-heading">加入频道</h2>
        <p className="remote-secondary">当前服务 · {location.host}</p></div>
      <form onSubmit={join}>
        <TextInput label="频道号" value={number} width="100%" inputMode="numeric"
          onChange={value => setNumber(value.slice(0, 12))} />
        <TextInput label="频道内设备名称" value={name} width="100%"
          onChange={value => onNameChange(value.slice(0, 48))} />
        {error && <p role="alert">{error}</p>}
        <div className="form-actions join-actions">
          <Button type="submit" variant="primary" label={joining ? '正在加入' : '加入频道'} isDisabled={joining || !number.trim()} />
          {joining && <Button label="取消加入" onClick={leave} />}
        </div>
      </form>
    </section></Card>
  </div>;

  return <>
    <section className="remote-channel" aria-labelledby="channel-heading" hidden={page !== 'channel'}>
    <header className="remote-channel-header">
      <div><h2 id="channel-heading">频道 {channel.number}</h2><p className="remote-secondary">{channel.name}</p></div>
      <p role="status" className="remote-connected">已连接</p>
    </header>
    <div className="remote-field">
      <div className="remote-camera">
        <CameraPreview stream={preview} />
        <div className="remote-camera-tools">
          <p className="remote-secondary">{displayedFacing === 'user' ? '前置镜头' : '后置镜头'}</p>
          <Button label={switching ? '正在切换…' : '切换镜头'} onClick={() => void switchCamera()}
            isDisabled={!videoAvailable || switching || (status?.active && !status.ready) ||
              !camera.canSwitchCamera(session.current?.key ?? '')} />
          <Button label="放大" onClick={() => setEnlarged(true)} isDisabled={!preview} />
        </div>
      </div>
      <aside className="remote-share" aria-label="共享控制">
        <div>
          <h3>{status?.ready ? '正在共享' : switching ? '正在切换镜头' : status?.active ? '正在开启共享' : '未共享'}</h3>
          <p role={status?.error ? 'alert' : 'status'} className="remote-secondary">
            {status?.ready && !status.error ? '同频道的管理台可以查看此画面。' :
              status?.text || (videoAvailable ? '开启后，画面会共享到当前频道。' : '当前服务无法提供视频。')}
          </p>
        </div>
        <Button label={status?.active ? '停止共享' : '开始共享'} variant="primary" width="100%"
          isDisabled={!videoAvailable || switching} onClick={toggleCamera} />
        <Button label="离开频道" onClick={() => status?.active || switching || callActive ? setConfirmLeave(true) : leave()}
          width="100%" />
      </aside>
    </div>
    <Dialog isOpen={enlarged} onOpenChange={setEnlarged} aria-label="本机预览" width="min(68rem, calc(100vw - 32px))">
      <div className="remote-expanded">
        <div className="remote-channel-header"><h3>本机预览</h3><Button label="收起画面" onClick={() => setEnlarged(false)} /></div>
        {enlarged && <CameraPreview stream={preview} />}
      </div>
    </Dialog>
    <AlertDialog isOpen={confirmLeave} onOpenChange={setConfirmLeave} title="离开频道？"
      description="离开频道会结束正在进行的共享和通话。" cancelLabel="取消" actionLabel="离开频道" onAction={leave}
      width="min(400px, calc(100vw - 32px))" />
    </section>
    {callGrant && <div className={page === 'settings' ? 'remote-narrow' : undefined}>
      <ChannelCall grant={callGrant} showWhenIdle={page === 'channel'} onActivityChange={setCallActive} />
    </div>}
  </>;
}
