const CACHE_NAME = 'terasa-hub-v3';
const SHELL_ASSETS = ['/style.css', '/app.js', '/js/command-palette.js', '/js/watch-voice.js', '/js/watch-features.js', '/js/watch-cursors.js', '/manifest.json', '/icon.svg'];

self.addEventListener('install', (e) => {
  e.waitUntil(caches.open(CACHE_NAME).then(c => c.addAll(SHELL_ASSETS)).catch(() => {}));
  self.skipWaiting();
});

self.addEventListener('activate', (e) => {
  e.waitUntil(
    caches.keys().then(keys => Promise.all(keys.filter(k => k !== CACHE_NAME).map(k => caches.delete(k))))
  );
  self.clients.claim();
});

self.addEventListener('fetch', (e) => {
  const url = new URL(e.request.url);
  if (e.request.method !== 'GET' || url.pathname.startsWith('/api/') || url.pathname.startsWith('/hubs/')) return;
  e.respondWith(
    fetch(e.request).catch(() => caches.match(e.request))
  );
});
