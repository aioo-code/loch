const bridge = window.chrome.webview;
const canvas = document.querySelector('canvas');
const context = canvas.getContext('2d');
const promote = document.querySelector('#promote');
let decoder;
let setupCodec;
let stream;
let timestamp;
let reported;
let statsTimer;
let statsStarted;
let receivedBytes;
let decodedFrames;
let lastKeyframeRequest;

function clearDecoder() {
  if (decoder && decoder.state !== 'closed') decoder.close();
  decoder = undefined;
  setupCodec = undefined;
}

function orient(turns) {
  canvas.style.setProperty('--rotation', `${turns * 90}deg`);
  canvas.toggleAttribute('data-quarter-turn', turns % 2 !== 0);
}

function reset(id, turns, promotable) {
  clearDecoder();
  clearInterval(statsTimer);
  stream = id;
  promote.hidden = !(id && promotable);
  timestamp = 0;
  reported = false;
  lastKeyframeRequest = -Infinity;
  orient(turns);
  context.clearRect(0, 0, canvas.width, canvas.height);
  if (id) {
    beginSample(performance.now());
    statsTimer = setInterval(publishStats, 1000);
  }
}

function beginSample(now) {
  statsStarted = now;
  receivedBytes = 0;
  decodedFrames = 0;
}

function publishStats() {
  const now = performance.now();
  const seconds = (now - statsStarted) / 1000;
  bridge.postMessage({ type: 'stats', stream, fps: decodedFrames / seconds, bitrate: receivedBytes * 8 / seconds });
  beginSample(now);
}

function requestKeyframe() {
  const now = performance.now();
  if (now - lastKeyframeRequest < 500) return;
  lastKeyframeRequest = now;
  bridge.postMessage({ type: 'need-keyframe', stream });
}

function recover() {
  clearDecoder();
  reported = false;
  requestKeyframe();
  bridge.postMessage({ type: 'error', stream });
}

function inspectFrame(frame) {
  let profile;
  let key = false;
  for (let offset = 0; offset + 3 < frame.length; offset++) {
    if (frame[offset] !== 0 || frame[offset + 1] !== 0 || frame[offset + 2] !== 1) continue;
    const type = frame[offset + 3] & 31;
    if (type === 5) key = true;
    if (type === 7 && offset + 6 < frame.length) {
      profile = Array.from(frame.subarray(offset + 4, offset + 7), value =>
        value.toString(16).padStart(2, '0')).join('');
    }
  }
  return { key, profile };
}

function show(encoded) {
  const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
  receivedBytes += bytes.length;
  const { key, profile } = inspectFrame(bytes);
  if (decoder && decoder.decodeQueueSize >= 4) {
    clearDecoder();
    reported = false;
  }
  const codec = profile ? 'avc1.' + profile : setupCodec;
  if (decoder?.state !== 'configured' || codec !== setupCodec) {
    if (!key || !codec) {
      requestKeyframe();
      return;
    }
    clearDecoder();
    const id = stream;
    const next = new VideoDecoder({
      output(frame) {
        try {
          if (decoder !== next || stream !== id) return;
          const resized = canvas.width !== frame.displayWidth || canvas.height !== frame.displayHeight;
          if (resized) {
            canvas.width = frame.displayWidth;
            canvas.height = frame.displayHeight;
          }
          context.drawImage(frame, 0, 0, canvas.width, canvas.height);
          decodedFrames++;
          if (resized || !reported) {
            reported = true;
            bridge.postMessage({ type: 'frame', stream: id, width: canvas.width, height: canvas.height });
          }
        } finally {
          frame.close();
        }
      },
      error() {
        if (decoder === next && stream === id) recover();
      }
    });
    decoder = next;
    setupCodec = codec;
    decoder.configure({ codec, optimizeForLatency: true });
  }
  decoder.decode(new EncodedVideoChunk({
    type: key ? 'key' : 'delta', timestamp: timestamp++ * 50000, data: bytes
  }));
}

bridge.addEventListener('message', ({ data: message }) => {
  if (message.type === 'reset') {
    reset(message.stream, message.turns, message.promotable);
    return;
  }
  if (message.stream !== stream) return;
  if (message.type === 'promotion') {
    promote.hidden = !message.enabled;
    return;
  }
  if (message.type === 'rotate') {
    orient(message.turns);
    return;
  }
  if (message.type !== 'frame') return;
  try {
    show(message.data);
  } catch {
    recover();
  } finally {
    bridge.postMessage({ type: 'frame-processed', stream });
  }
});

promote.addEventListener('click', () => {
  if (stream && !promote.hidden) bridge.postMessage({ type: 'promote', stream });
});
