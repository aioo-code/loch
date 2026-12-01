export type AudioKind = 'voice' | 'sound';
export type AudioStatus = { active: boolean; text: string; error?: boolean; ready?: boolean; actionRequired?: boolean };
type SoundStats = {
  type: 'sound-stats';
  received: number;
  dropped: number;
  underruns: number;
  fullScaleSamples: number;
  peak: number;
  queuedPackets: number;
  targetPackets: number;
};
type SoundPlayback = { volume?: number; onStats?: (stats: SoundStats) => void };
type Notify = (status: AudioStatus) => void;
type Link = {
  origin: string;
  state: Notify;
  socket?: WebSocket;
  node?: AudioWorkletNode;
  microphone?: MediaStream;
  input?: MediaStreamAudioSourceNode;
  gain?: GainNode;
  soundVolume: number;
  ready: boolean;
  timeout?: number;
};

const sampleRate = 48_000;
const packetSamples = 960;
export const defaultSoundVolume = 200;
export const maxSoundVolume = 400;

export class AudioSharing {
  private readonly links = new Map<string, Link>();
  private context?: AudioContext;
  private worklet?: Promise<void>;
  private soundLimiter?: DynamicsCompressorNode;
  private peakGuard?: WaveShaperNode;

  prepare() {
    try {
      void this.getContext().resume().catch(() => {});
    } catch {
      // Report unsupported audio APIs when the user tries to start audio.
    }
  }

  private getContext() {
    const context = this.context ??= new AudioContext({ sampleRate });
    if (context.sampleRate !== sampleRate || !context.audioWorklet)
      throw new Error('当前浏览器不支持所需的实时音频接口。');
    return context;
  }

  async start(origin: string, token: string, session: string, kind: AudioKind, notify: Notify, sound?: SoundPlayback) {
    const key = origin + '/' + kind;
    if (this.links.has(key)) return;

    const link: Link = { origin, state: notify, ready: false, soundVolume: sound?.volume ?? defaultSoundVolume };
    this.links.set(key, link);
    notify({ active: true, text: kind === 'voice' ? '正在打开麦克风…' : '正在连接电脑声音…' });

    try {
      const context = this.getContext();
      const playback = context.resume().then(() => true, () => false);
      if (kind === 'voice') {
        const stream = await navigator.mediaDevices.getUserMedia({
          audio: { channelCount: { ideal: 1 }, echoCancellation: true, noiseSuppression: true, autoGainControl: true }
        });
        if (this.links.get(key) !== link) {
          stream.getTracks().forEach(track => track.stop());
          return;
        }
        link.microphone = stream;
      }
      let timer: number | undefined;
      const running = await Promise.race([playback, new Promise<boolean>(resolve => {
        timer = window.setTimeout(() => resolve(false), 1200);
      })]);
      window.clearTimeout(timer);
      if (!running || context.state !== 'running') {
        this.close(key, link, kind === 'voice' ? '请在手机上点「共享麦克风」。' : '请在手机上点「收听电脑声音」。', false, true);
        return;
      }
      await (this.worklet ??= context.audioWorklet.addModule('/audio-worklet.js').catch(error => {
        this.worklet = undefined;
        throw error;
      }));
      if (this.links.get(key) !== link) return;

      const voice = kind === 'voice';
      const node = new AudioWorkletNode(context, voice ? 'loch-voice-capture' : 'loch-sound-player', {
        numberOfInputs: voice ? 1 : 0,
        numberOfOutputs: 1,
        outputChannelCount: [voice ? 1 : 2],
        ...(voice ? { channelCount: 1, channelCountMode: 'explicit' as const } : {})
      });
      link.node = node;
      if (!voice) {
        let last = 'waiting';
        node.port.onmessage = ({ data }: MessageEvent<string | SoundStats>) => {
          if (!link.ready) return;
          if (typeof data === 'object' && data.type === 'sound-stats') {
            sound?.onStats?.(data);
            return;
          }
          if (typeof data !== 'string' || data === last || !['waiting', 'silent', 'audible'].includes(data)) return;
          last = data;
          notify({ active: true, ready: true, text: data === 'audible' ? '正在收听电脑声音'
            : data === 'silent' ? '已接通，声音很低或暂无声音' : '已接通，等待电脑声音' });
        };
      }
      const url = new URL('/device/v1/audio', origin);
      url.protocol = 'wss:';
      const socket = new WebSocket(url);
      socket.binaryType = 'arraybuffer';
      link.socket = socket;
      link.timeout = window.setTimeout(() => this.close(key, link, '音频连接超时。', true), 8000);
      socket.addEventListener('open', () => {
        if (this.links.get(key) === link) socket.send(JSON.stringify({ token, session, kind }));
      });
      socket.addEventListener('message', event => {
        if (this.links.get(key) !== link) return;
        if (typeof event.data === 'string') {
          try {
            const format = JSON.parse(event.data);
            if (format.type !== 'audio-ready' || format.format !== 'pcm-s16le' ||
                format.sampleRate !== sampleRate || format.packetSamples !== packetSamples ||
                format.channels !== (voice ? 1 : 2)) throw new Error();
          } catch {
            this.close(key, link, '电脑返回了不兼容的音频格式。', true);
            return;
          }
          window.clearTimeout(link.timeout);
          link.ready = true;
          notify({ active: true, ready: true, text: voice ? '麦克风共享中' : '已接通，等待电脑声音' });
          return;
        }
        if (!voice && link.ready && event.data instanceof ArrayBuffer && event.data.byteLength === packetSamples * 4)
          node.port.postMessage(event.data, [event.data]);
      });
      socket.addEventListener('close', event => {
        this.close(key, link, event.code === 1008 && event.reason ? event.reason : '电脑已结束音频连接。', event.code === 1008);
      });
      if (voice) {
        node.connect(context.destination);
      } else {
        const gain = context.createGain();
        link.gain = gain;
        gain.gain.value = link.soundVolume / 100;
        if (!this.soundLimiter) {
          const limiter = context.createDynamicsCompressor();
          limiter.threshold.value = -4;
          limiter.knee.value = 4;
          limiter.ratio.value = 20;
          limiter.attack.value = 0.003;
          limiter.release.value = 0.12;
          const guard = context.createWaveShaper();
          guard.curve = Float32Array.from({ length: 1025 }, (_, index) => {
            const amplitude = index / 512 - 1;
            const excess = Math.max(0, Math.abs(amplitude) - 0.8);
            return amplitude - Math.sign(amplitude) * excess * excess * 1.25;
          });
          limiter.connect(guard);
          guard.connect(context.destination);
          this.peakGuard = guard;
          this.soundLimiter = limiter;
        }
        node.connect(gain);
        gain.connect(this.soundLimiter);
      }
      if (link.microphone) {
        link.input = context.createMediaStreamSource(link.microphone);
        link.input.connect(node);
        for (const track of link.microphone.getAudioTracks()) {
          track.addEventListener('ended', () => this.close(key, link, '麦克风已停止。'), { once: true });
        }
        node.port.onmessage = ({ data }) => {
          if (link.ready && socket.readyState === WebSocket.OPEN && socket.bufferedAmount < packetSamples * 2 * 4)
            socket.send(data);
        };
      }
    } catch (error) {
      const requiresPermission = error instanceof DOMException && error.name === 'NotAllowedError';
      const message = requiresPermission
        ? '请允许浏览器使用麦克风，再点共享。'
        : error instanceof Error ? error.message : '无法开启音频。';
      this.close(key, link, message, true, requiresPermission);
    }
  }

  setSoundVolume(origin: string, percent: number) {
    const link = this.links.get(origin + '/sound');
    if (!link) return;
    link.soundVolume = percent;
    if (link.gain && this.context)
      link.gain.gain.setTargetAtTime(percent / 100, this.context.currentTime, 0.02);
  }

  stop(origin?: string, kind?: AudioKind) {
    for (const [key, link] of this.links) {
      if ((origin === undefined || link.origin === origin) && (kind === undefined || key === origin + '/' + kind))
        this.close(key, link, '');
    }
  }

  dispose() {
    this.stop();
    this.soundLimiter?.disconnect();
    this.peakGuard?.disconnect();
    void this.context?.close().catch(() => {});
    this.context = undefined;
    this.worklet = undefined;
    this.soundLimiter = undefined;
    this.peakGuard = undefined;
  }

  private close(key: string, link: Link, text: string, error = false, actionRequired = false) {
    if (this.links.get(key) !== link) return;
    this.links.delete(key);
    window.clearTimeout(link.timeout);
    link.ready = false;
    link.socket?.close();
    link.input?.disconnect();
    link.node?.disconnect();
    link.node?.port.close();
    link.gain?.disconnect();
    link.microphone?.getTracks().forEach(track => track.stop());
    link.state({ active: false, text, error, actionRequired });
  }
}
