const prefix = 'lan-device-bridge-';
const cacheName = prefix + '__BUILD_HASH__';
const shell = ['/', '/app.js', '/app.css', '/app.webmanifest', '/loch-logo.png',
  '/loch-icon-192.png', '/loch-icon-512.png', '/audio-worklet.js'];

self.addEventListener('install', event => {
  event.waitUntil(caches.open(cacheName).then(cache => cache.addAll(shell)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', event => {
  event.waitUntil(caches.keys().then(keys => Promise.all(
    keys.filter(key => key.startsWith(prefix) && key !== cacheName).map(key => caches.delete(key))
  )));
});

self.addEventListener('fetch', event => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || url.origin !== self.location.origin ||
      (event.request.mode !== 'navigate' && !shell.includes(url.pathname))) return;

  event.respondWith(caches.open(cacheName).then(async cache => {
    const resource = event.request.mode === 'navigate' ? '/' : url.pathname;
    return (await cache.match(resource)) ?? fetch(event.request);
  }));
});
