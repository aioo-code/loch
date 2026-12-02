import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';

const sampleRate = 48_000;
const packetSamples = 960;
const source = readFileSync(new URL('../web/public/audio-worklet.js', import.meta.url), 'utf8');

function player(mono = false) {
  let SoundPlayer;
  const reports = [];
  const context = {
    sampleRate,
    currentFrame: 0,
    AudioWorkletProcessor: class {
      port = { postMessage(message) { if (message.type === 'sound-stats') reports.push(message); } };
    },
    registerProcessor(name, constructor) {
      if (name === 'loch-sound-player') SoundPlayer = constructor;
    }
  };
  runInNewContext(source, context);
  const instance = new SoundPlayer({ processorOptions: { mono } });
  return {
    instance,
    reports,
    enqueue(count, sample = 16384) {
      for (let index = 0; index < count; index++) {
        const packet = new Int16Array(packetSamples * (mono ? 1 : 2));
        packet.fill(sample);
        instance.port.onmessage({ data: packet.buffer });
      }
    },
    render(frames) {
      const result = [];
      for (let offset = 0; offset < frames; offset += 120) {
        const length = Math.min(120, frames - offset);
        const left = new Float32Array(length);
        instance.process([], [[left, new Float32Array(length)]]);
        result.push(...left);
        context.currentFrame += length;
      }
      return result;
    }
  };
}

test('jitter recovery fades out the lost packet and prebuffers before resuming', () => {
  const audio = player();
  audio.enqueue(3);
  const first = audio.render(packetSamples * 3);
  assert.equal(first[0], 0);
  assert.equal(first.at(-1), 0.5);
  const lost = audio.render(252);
  assert.equal(lost[0], 0.5);
  assert.equal(lost.at(-1), 0);
  assert.equal(audio.instance.underruns, 1);
  assert.equal(audio.instance.targetPackets, 4);

  audio.enqueue(3);
  assert.ok(audio.render(120).every(value => value === 0));
  audio.enqueue(1);
  const resumed = audio.render(360);
  assert.equal(resumed[0], 0);
  assert.equal(resumed.at(-1), 0.5);
});

test('burst input stays bounded and begins the skip with a continuous sample', () => {
  const audio = player();
  audio.enqueue(3);
  audio.render(480);
  audio.enqueue(10, -16384);
  assert.equal(audio.instance.queue.length, 8);
  assert.equal(audio.instance.dropped, 4);
  const boundary = audio.render(840);
  assert.equal(boundary[479], 0.5);
  assert.equal(boundary[480], 0.5);
  assert.equal(boundary.at(-1), -0.5);
});

test('stable audio keeps a short queue and reports full-scale input samples', () => {
  const audio = player();
  audio.enqueue(3, 32767);
  for (let tick = 0; tick < 108; tick++) {
    audio.render(packetSamples);
    audio.enqueue(1, 32767);
  }
  assert.equal(audio.reports.length, 1);
  assert.equal(audio.reports[0].targetPackets, 3);
  assert.equal(audio.reports[0].underruns, 0);
  assert.equal(audio.reports[0].dropped, 0);
  assert.equal(audio.reports[0].peak, 32767);
  assert.ok(audio.reports[0].fullScaleSamples >= sampleRate * 4);
});

test('call audio consumes mono packets and plays the same sample on both outputs', () => {
  const audio = player(true);
  audio.enqueue(3);
  const left = new Float32Array(packetSamples);
  const right = new Float32Array(packetSamples);
  audio.instance.process([], [[left, right]]);
  assert.deepEqual(left, right);
  assert.equal(left.at(-1), 0.5);
  assert.equal(audio.instance.offset, packetSamples);
});
