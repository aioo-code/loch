const sampleRate = 48_000;
const packetBytes = 1920;
const headerBytes = 16;

export class CallAudio {
  private readonly context = new AudioContext({ sampleRate });
  private microphone?: MediaStream;
  private input?: MediaStreamAudioSourceNode;
  private capture?: AudioWorkletNode;
  private player?: AudioWorkletNode;
  private closed = false;
  private muted = false;
  private id?: Uint8Array;
  private readonly playback = this.context.resume().then(() => true, () => false);

  async start(socket: WebSocket, callId: string, failed: () => void) {
    if (this.context.sampleRate !== sampleRate || !this.context.audioWorklet)
      throw new Error('当前浏览器无法提供通话音频。');
    const identifier = callId.replaceAll('-', '').match(/^[a-f0-9]{32}$/i)?.[0];
    if (!identifier) throw new Error('通话标识无效。');
    const id = this.id = Uint8Array.from(identifier.match(/.{2}/g)!, byte => Number.parseInt(byte, 16));
    const microphone = await navigator.mediaDevices.getUserMedia({
      audio: { channelCount: { ideal: 1 }, echoCancellation: true, noiseSuppression: true, autoGainControl: true }
    });
    if (this.closed) {
      microphone.getTracks().forEach(track => track.stop());
      return;
    }
    this.microphone = microphone;
    for (const track of microphone.getAudioTracks()) track.addEventListener('ended', failed, { once: true });
    await this.context.audioWorklet.addModule('/audio-worklet.js');
    if (this.closed) return;
    if (!await this.playback || this.context.state !== 'running')
      throw new Error('请在手机上重新发起或接听通话。');
    if (this.closed) return;

    const capture = this.capture = new AudioWorkletNode(this.context, 'loch-voice-capture', {
      numberOfInputs: 1, numberOfOutputs: 1, channelCount: 1,
      channelCountMode: 'explicit', outputChannelCount: [1]
    });
    capture.port.onmessage = ({ data }: MessageEvent<ArrayBuffer>) => {
      if (this.closed || this.muted || socket.readyState !== WebSocket.OPEN || socket.bufferedAmount >= packetBytes * 4)
        return;
      const packet = new Uint8Array(headerBytes + packetBytes);
      packet.set(id);
      packet.set(new Uint8Array(data), headerBytes);
      socket.send(packet);
    };
    this.input = this.context.createMediaStreamSource(microphone);
    this.input.connect(capture);
    capture.connect(this.context.destination);
    this.player = new AudioWorkletNode(this.context, 'loch-sound-player', {
      numberOfInputs: 0, numberOfOutputs: 1, outputChannelCount: [2], processorOptions: { mono: true }
    });
    this.player.connect(this.context.destination);
  }

  receive(packet: ArrayBuffer) {
    if (packet.byteLength !== packetBytes + headerBytes || !this.id || !this.player) return;
    const header = new Uint8Array(packet, 0, headerBytes);
    if (!this.id.every((byte, index) => byte === header[index])) return;
    const samples = packet.slice(headerBytes);
    this.player.port.postMessage(samples, [samples]);
  }

  setMuted(muted: boolean) {
    this.muted = muted;
  }

  stop() {
    if (this.closed) return;
    this.closed = true;
    this.microphone?.getTracks().forEach(track => track.stop());
    this.input?.disconnect();
    this.capture?.port.close();
    this.capture?.disconnect();
    this.player?.port.close();
    this.player?.disconnect();
    void this.context.close().catch(() => {});
  }
}
