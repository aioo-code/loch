export type CameraStatus = { active: boolean; text: string; error?: boolean; ready?: boolean; actionRequired?: boolean };

const profiles = {
  Low: { longSide: 854, shortSide: 480, frameRate: 24, maxBitrate: 1_200_000, startKbps: 750 },
  Standard: { longSide: 1280, shortSide: 720, frameRate: 30, maxBitrate: 3_500_000, startKbps: 1500 },
  High: { longSide: 1920, shortSide: 1080, frameRate: 30, maxBitrate: 8_000_000, startKbps: 2200 }
};
export type CameraQuality = keyof typeof profiles;
export type CameraFacing = 'environment' | 'user';

export function isCameraQuality(quality: unknown): quality is CameraQuality {
  return typeof quality === 'string' && Object.hasOwn(profiles, quality);
}

type Share = {
  id: string;
  socket: WebSocket;
  notify: (status: CameraStatus) => void;
  abort: AbortController;
  peer?: RTCPeerConnection;
  sender?: RTCRtpSender;
  quality: CameraQuality;
  answered: boolean;
  update: Promise<void>;
  timeout?: number;
  statsTimer?: number;
  offered: boolean;
};

export class CameraSharing {
  private camera?: Promise<MediaStream>;
  private readonly shares = new Map<string, Share>();

  canSwitchCamera(origin: string) {
    return this.shares.size === 0 || (this.shares.size === 1 && this.shares.has(origin));
  }

  async start(origin: string, socket: WebSocket, quality: CameraQuality, diagnostics: boolean, notify: Share['notify'],
    preview?: { facing: CameraFacing; onStream: (stream: MediaStream) => void }) {
    if (this.shares.has(origin) || socket.readyState !== WebSocket.OPEN) return;

    const share: Share = {
      id: crypto.randomUUID(), socket, notify, abort: new AbortController(), offered: false,
      quality, answered: false, update: Promise.resolve()
    };
    this.shares.set(origin, share);
    notify({ active: true, text: '正在准备摄像头…' });
    try {
      const stream = await this.capture(preview?.facing);
      if (share.abort.signal.aborted) return;

      const codecs = RTCRtpSender.getCapabilities('video')?.codecs.filter(codec =>
        codec.mimeType.toLowerCase() === 'video/h264' && codec.sdpFmtpLine?.includes('packetization-mode=1'));
      if (!codecs?.length) throw new Error('当前浏览器无法发送 H.264 视频。');

      const peer = new RTCPeerConnection({ iceServers: [] });
      share.peer = peer;
      const track = stream.getVideoTracks()[0];
      if (!track || track.readyState !== 'live') throw new Error('摄像头未能启动。');

      preview?.onStream(stream);
      track.contentHint = 'detail';
      const transceiver = peer.addTransceiver(track, {
        direction: 'sendonly', streams: [stream], sendEncodings: [encoding(track, share.quality)]
      });
      share.sender = transceiver.sender;
      transceiver.setCodecPreferences(codecs);
      peer.addEventListener('connectionstatechange', () => {
        if (share.abort.signal.aborted) return;
        if (peer.connectionState === 'connected') {
          window.clearTimeout(share.timeout);
          if (diagnostics && share.statsTimer === undefined) share.statsTimer = recordSenderStats(peer, share);
          notify({ active: true, ready: true, text: '摄像头共享中' });
        } else if (peer.connectionState === 'failed' || peer.connectionState === 'disconnected') {
          this.stop(origin, '视频连接已断开。', true);
        }
      });

      await peer.setLocalDescription(await peer.createOffer());
      await waitForCandidates(peer, share.abort.signal);
      if (share.abort.signal.aborted) return;
      const sdp = peer.localDescription?.sdp;
      if (!sdp) throw new Error('浏览器未生成视频连接信息。');

      socket.send(JSON.stringify({ type: 'video-offer', id: share.id, sdp }));
      share.offered = true;
      share.timeout = window.setTimeout(() => this.stop(origin, '视频连接超时，请重试。', true), 12000);
      notify({ active: true, text: '正在建立视频连接…' });
    } catch (error) {
      if (!share.abort.signal.aborted) {
        const requiresPermission = error instanceof DOMException && error.name === 'NotAllowedError';
        const message = requiresPermission
          ? '请允许浏览器使用摄像头，再点共享。'
          : error instanceof Error ? error.message : '无法共享摄像头。';
        this.stop(origin, message, true, requiresPermission);
      }
    }
  }

  async answer(origin: string, id: string, sdp: string) {
    const share = this.shares.get(origin);
    if (share?.id !== id || !share.peer) return;
    try {
      await share.peer.setRemoteDescription({ type: 'answer', sdp: withStartBitrate(sdp, profiles[share.quality].startKbps) });
      share.answered = true;
      this.updateQuality(share);
    } catch {
      if (!share.abort.signal.aborted) this.stop(origin, '电脑的视频应答无法使用。', true);
    }
  }

  setQuality(origin: string, quality: CameraQuality) {
    const share = this.shares.get(origin);
    if (!share || share.quality === quality) return;
    share.quality = quality;
    if (share.answered) this.updateQuality(share);
  }

  private updateQuality(share: Share) {
    share.update = share.update.then(async () => {
      const sender = share.sender;
      const track = sender?.track;
      if (share.abort.signal.aborted || !sender || !track) return;
      const parameters = sender.getParameters();
      Object.assign(parameters.encodings[0], encoding(track, share.quality));
      await sender.setParameters(parameters);
    }).catch(() => {
      if (!share.abort.signal.aborted) {
        share.notify({ active: true, ready: share.peer?.connectionState === 'connected',
          text: '当前浏览器未能切换摄像头画质。', error: true });
      }
    });
  }

  reject(origin: string, id: string, message: string) {
    if (this.shares.get(origin)?.id === id) this.stop(origin, message, true);
  }

  stop(origin: string, text = '', error = false, actionRequired = false) {
    const share = this.shares.get(origin);
    if (!share) return;

    this.shares.delete(origin);
    share.abort.abort();
    window.clearTimeout(share.timeout);
    window.clearInterval(share.statsTimer);
    share.peer?.close();
    if (share.offered && share.socket.readyState === WebSocket.OPEN) {
      share.socket.send(JSON.stringify({ type: 'video-stop', id: share.id }));
    }

    let released: Promise<void> | undefined;
    if (this.shares.size === 0) {
      const oldCamera = this.camera;
      this.camera = undefined;
      released = oldCamera?.then(stream => stream.getTracks().forEach(track => track.stop()), () => {});
    }
    share.notify({ active: false, text, error, actionRequired });
    return released;
  }

  stopAll(text = '') {
    for (const origin of this.shares.keys()) this.stop(origin, text);
  }

  private capture(facing: CameraFacing = 'environment') {
    if (!this.camera) {
      const pending = navigator.mediaDevices.getUserMedia({
        video: {
          facingMode: { ideal: facing },
          width: { ideal: profiles.High.longSide },
          height: { ideal: profiles.High.shortSide },
          frameRate: { ideal: profiles.High.frameRate, max: profiles.High.frameRate }
        },
        audio: false
      });
      this.camera = pending;
      void pending.then(stream => {
        stream.getVideoTracks()[0]?.addEventListener('ended', () => {
          if (this.camera === pending) this.stopAll('摄像头已停止。');
        }, { once: true });
      }, () => {});
    }
    return this.camera;
  }
}

function withStartBitrate(sdp: string, startKbps: number): string {
  const h264 = new Set([...sdp.matchAll(/^a=rtpmap:(\d+) H264\/90000\r?$/gim)].map(match => match[1]));
  return sdp.replace(/^a=fmtp:(\d+) ([^\r\n]*)/gm, (line, payload: string, parameters: string) => {
    // Chromium uses this as a starting estimate and continues normal adaptation afterwards.
    if (!h264.has(payload) || /(?:^|;)\s*x-google-start-bitrate=/.test(parameters)) return line;
    return `${line};x-google-start-bitrate=${startKbps}`;
  });
}

type VideoReport = RTCStats & Partial<{
  kind: string; mediaType: string; remoteId: string; mediaSourceId: string; transportId: string; selectedCandidatePairId: string;
  frames: number; framesEncoded: number; framesPerSecond: number; bytesSent: number;
  frameWidth: number; frameHeight: number; qualityLimitationReason: string;
  availableOutgoingBitrate: number; fractionLost: number; jitter: number;
  roundTripTime: number; currentRoundTripTime: number;
}>;

function recordSenderStats(peer: RTCPeerConnection, share: Share): number {
  let previous: { timestamp: number; frames?: number; captured?: number; bytes?: number } | undefined;
  let reading = false;
  async function collect() {
    if (reading || share.abort.signal.aborted) return;
    reading = true;
    try {
      const report = new Map<string, VideoReport>();
      (await peer.getStats()).forEach((item, id) => report.set(id, item));
      const out = [...report.values()].find(item => item.type === 'outbound-rtp' && (item.kind ?? item.mediaType) === 'video');
      if (!out || share.abort.signal.aborted || share.socket.readyState !== WebSocket.OPEN) return;
      const remote = report.get(out.remoteId ?? '');
      const source = report.get(out.mediaSourceId ?? '');
      const transport = report.get(out.transportId ?? '');
      const pair = report.get(transport?.selectedCandidatePairId ?? '');
      const elapsed = previous ? (out.timestamp - previous.timestamp) / 1000 : 0;
      const rate = (current?: number, old?: number) =>
        elapsed > 0 && current !== undefined && old !== undefined && current >= old
          ? (current - old) / elapsed : undefined;
      const bits = rate(out.bytesSent, previous?.bytes);
      const rtt = remote?.roundTripTime ?? pair?.currentRoundTripTime;
      const stats = {
        captureFps: rate(source?.frames, previous?.captured) ?? source?.framesPerSecond,
        encodedFps: rate(out.framesEncoded, previous?.frames) ?? out.framesPerSecond,
        bitrate: bits === undefined ? undefined : bits * 8,
        availableBitrate: pair?.availableOutgoingBitrate,
        lossFraction: remote?.fractionLost,
        jitterMs: remote?.jitter === undefined ? undefined : remote.jitter * 1000,
        rttMs: rtt === undefined ? undefined : rtt * 1000,
        width: out.frameWidth,
        height: out.frameHeight,
        limitation: out.qualityLimitationReason
      };
      previous = { timestamp: out.timestamp, frames: out.framesEncoded, captured: source?.frames, bytes: out.bytesSent };
      share.socket.send(JSON.stringify({ type: 'video-stats', id: share.id, stats }));
    } catch {
      // Diagnostics must not interrupt sharing on browsers that fail to report statistics.
    } finally {
      reading = false;
    }
  }
  void collect();
  return window.setInterval(collect, 2000);
}

function encoding(track: MediaStreamTrack, quality: CameraQuality): RTCRtpEncodingParameters {
  const { width = 0, height = 0 } = track.getSettings();
  const { longSide, shortSide, frameRate, maxBitrate } = profiles[quality];
  return {
    maxBitrate,
    maxFramerate: frameRate,
    scaleResolutionDownBy: Math.max(1, Math.max(width, height) / longSide, Math.min(width, height) / shortSide)
  };
}

function waitForCandidates(peer: RTCPeerConnection, signal: AbortSignal) {
  if (peer.iceGatheringState === 'complete') return Promise.resolve();
  return new Promise<void>((resolve, reject) => {
    const timeout = window.setTimeout(() => finish(new Error('浏览器查找局域网地址超时。')), 4000);
    const changed = () => {
      if (peer.iceGatheringState === 'complete') finish();
    };
    const aborted = () => finish(signal.reason);
    function finish(error?: unknown) {
      window.clearTimeout(timeout);
      peer.removeEventListener('icegatheringstatechange', changed);
      signal.removeEventListener('abort', aborted);
      if (error) reject(error);
      else resolve();
    }
    peer.addEventListener('icegatheringstatechange', changed);
    signal.addEventListener('abort', aborted);
    if (signal.aborted) aborted();
    else changed();
  });
}
