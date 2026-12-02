const prefix = 'lan-device-bridge-';
const cacheName = prefix + '__BUILD_HASH__';
const shell = ['/', '/pwa/app.js', '/pwa/app.css', '/app.webmanifest', '/loch-logo.png',
  '/loch-icon-192.png', '/loch-icon-512.png', '/audio-worklet.js'];

self.addEventListener('install', event => {
  event.waitUntil(caches.open(cacheName).then(cache =>
    cache.addAll(shell.map(path => new Request(path, { cache: 'reload' })))));
});

self.addEventListener('message', event => {
  if (event.data === 'activate-loch-update') event.waitUntil(self.skipWaiting());
});

self.addEventListener('activate', event => {
  event.waitUntil((async () => {
    const previous = (await caches.keys()).filter(key => key.startsWith(prefix) && key !== cacheName);
    await Promise.all(previous.map(key => caches.delete(key)));
    await self.clients.claim();
  })());
});

self.addEventListener('fetch', event => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || url.origin !== self.location.origin ||
      (event.request.mode !== 'navigate' && !shell.includes(url.pathname))) return;

  if (event.request.mode === 'navigate') {
    event.respondWith(fetch(event.request).catch(async () => {
      const cache = await caches.open(cacheName);
      return (await cache.match('/')) ?? Response.error();
    }));
    return;
  }
  event.respondWith(caches.open(cacheName).then(async cache =>
    (await cache.match(url.pathname)) ?? fetch(event.request)));
});
