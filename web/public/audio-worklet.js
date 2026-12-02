const packetSamples = 960;
const minSoundPackets = 3;
const maxTargetPackets = 6;
const maxSoundPackets = 8;
const soundFadeSamples = 240;

class VoiceCapture extends AudioWorkletProcessor {
  packet = new Int16Array(packetSamples);
  offset = 0;

  process(inputs) {
    const input = inputs[0]?.[0];
    if (!input) return true;
    for (const sample of input) {
      const clipped = Math.max(-1, Math.min(1, sample));
      this.packet[this.offset++] = clipped * (clipped < 0 ? 32768 : 32767);
      if (this.offset === packetSamples) {
        const buffer = this.packet.buffer;
        this.port.postMessage(buffer, [buffer]);
        this.packet = new Int16Array(packetSamples);
        this.offset = 0;
      }
    }
    return true;
  }
}

class SoundPlayer extends AudioWorkletProcessor {
  queue = [];
  packet;
  offset = 0;
  playing = false;
  targetPackets = minSoundPackets;
  stableSince = currentFrame;
  nextReport = currentFrame + sampleRate * 2;
  skipped = false;
  transition = 0;
  fromLeft = 0;
  fromRight = 0;
  previousLeft = 0;
  previousRight = 0;
  received = 0;
  dropped = 0;
  underruns = 0;
  fullScaleSamples = 0;
  peak = 0;
  lastPacket = -Infinity;
  lastSignal = -Infinity;
  signal = 'waiting';

  constructor(options) {
    super();
    this.mono = options?.processorOptions?.mono === true;
    this.port.onmessage = ({ data }) => {
      this.received++;
      if (this.queue.length >= maxSoundPackets) {
        this.queue.shift();
        this.dropped++;
        this.skipped = true;
        this.stableSince = currentFrame;
      }
      this.queue.push(new Int16Array(data));
    };
  }

  fadeFromPrevious() {
    this.fromLeft = this.previousLeft;
    this.fromRight = this.previousRight;
    this.transition = soundFadeSamples;
  }

  process(_inputs, outputs) {
    const [left, right] = outputs[0];
    if (!this.playing && this.queue.length >= this.targetPackets) {
      this.playing = true;
      this.stableSince = currentFrame;
      this.fadeFromPrevious();
    }
    if (this.playing && this.targetPackets > minSoundPackets && currentFrame - this.stableSince >= sampleRate * 20) {
      this.targetPackets--;
      this.stableSince = currentFrame;
    }
    for (let sample = 0; sample < left.length; sample++) {
      let nextLeft = 0;
      let nextRight = 0;
      if (this.playing && (!this.packet || this.offset === this.packet.length)) {
        this.packet = this.queue.shift();
        this.offset = 0;
        if (!this.packet) {
          this.playing = false;
          this.underruns++;
          this.targetPackets = Math.min(maxTargetPackets, this.targetPackets + 1);
          this.stableSince = currentFrame;
          this.fadeFromPrevious();
        } else if (this.skipped) {
          this.skipped = false;
          this.fadeFromPrevious();
        }
      }
      if (this.packet) {
        const l = this.packet[this.offset++];
        const r = this.mono ? l : this.packet[this.offset++];
        const leftPeak = Math.abs(l);
        const rightPeak = Math.abs(r);
        this.peak = Math.max(this.peak, leftPeak, rightPeak);
        this.fullScaleSamples += Number(leftPeak >= 32767) + Number(rightPeak >= 32767);
        this.lastPacket = currentFrame;
        if (leftPeak >= 24 || rightPeak >= 24) this.lastSignal = currentFrame;
        nextLeft = l / 32768;
        nextRight = r / 32768;
      }
      if (this.transition > 0) {
        const blend = this.transition-- / soundFadeSamples;
        nextLeft += (this.fromLeft - nextLeft) * blend;
        nextRight += (this.fromRight - nextRight) * blend;
      }
      left[sample] = this.previousLeft = nextLeft;
      right[sample] = this.previousRight = nextRight;
    }
    const signal = currentFrame - this.lastSignal < sampleRate / 2 ? 'audible'
      : currentFrame - this.lastPacket < sampleRate / 2 ? 'silent' : 'waiting';
    if (signal !== this.signal) {
      this.signal = signal;
      this.port.postMessage(signal);
    }
    if (currentFrame >= this.nextReport) {
      this.port.postMessage({
        type: 'sound-stats', received: this.received, dropped: this.dropped, underruns: this.underruns,
        fullScaleSamples: this.fullScaleSamples, peak: this.peak,
        queuedPackets: this.queue.length, targetPackets: this.targetPackets
      });
      this.received = this.dropped = this.underruns = this.fullScaleSamples = this.peak = 0;
      this.nextReport = currentFrame + sampleRate * 2;
    }
    return true;
  }
}

registerProcessor('loch-voice-capture', VoiceCapture);
registerProcessor('loch-sound-player', SoundPlayer);
