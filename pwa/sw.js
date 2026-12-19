const scope = self.registration.scope;
const prefix = `cameraguard-pwa:${scope}:`;
const buildRevision = 'local';
const previewMode = false;
const cacheName = prefix + buildRevision;
const assets = [
  './index.html', './style.css', './app.js', './catalog.js', './drive.js', './config.js',
  './vendor/hls.light.min.js', './manifest.webmanifest', './google-g.png', './icon-192.png', './icon-512.png', './icon-maskable.png',
];
if (previewMode) assets.push('./demo.mp4', './demo-poster.jpg');
const entry = new URL('./index.html', scope);
const playlists = new URL('./private-hls/', scope);
const media = new URL('./private-media/', scope);
const assetUrls = new Set(assets.map((path) => new URL(path, scope).href));

self.addEventListener('install', (event) => {
  event.waitUntil((async () => {
    const cache = await caches.open(cacheName);
    await cache.addAll(assets.map((path) => new Request(new URL(path, scope), { cache: 'reload' })));
    if (previewMode) await self.skipWaiting();
  })());
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    const keys = await caches.keys();
    await Promise.all(keys.filter((key) => key.startsWith(prefix) && key !== cacheName)
      .map((key) => caches.delete(key)));
    await self.clients.claim();
  })());
});

// Get transient authorization from the page making this request. The worker does
// not retain a token between requests or share an account with another tab.
async function requestFromPage(client, id, type) {
  if (!client) return null;
  const channel = new MessageChannel();
  try {
    return await new Promise((resolve) => {
      const timer = setTimeout(() => resolve(null), 2500);
      channel.port1.onmessage = (event) => {
        clearTimeout(timer);
        resolve(typeof event.data === 'string' ? event.data : null);
      };
      client.postMessage({ type, id }, [channel.port2]);
    });
  } finally {
    channel.port1.close();
  }
}

async function streamMedia(event, id) {
  const client = event.clientId ? await self.clients.get(event.clientId) : null;
  const token = await requestFromPage(client, id, 'media-auth');
  if (!token) return new Response(null, { status: 401 });

  const range = event.request.headers.get('Range');
  if (range && !/^bytes=(?:\d+-\d*|-\d+)$/.test(range)) return new Response(null, { status: 416 });
  const headers = new Headers({ Authorization: `Bearer ${token}` });
  if (range) headers.set('Range', range);

  try {
    const upstream = await fetch(`https://www.googleapis.com/drive/v3/files/${id}?alt=media`, {
      headers, cache: 'no-store', redirect: 'error', signal: event.request.signal,
    });
    if (upstream.status === 401) client.postMessage({ type: 'media-expired', id });
    if (!upstream.ok) return new Response(null, { status: upstream.status });

    const responseHeaders = new Headers({ 'Cache-Control': 'no-store' });
    for (const name of ['Content-Type', 'Content-Length', 'Content-Range', 'Accept-Ranges']) {
      const value = upstream.headers.get(name);
      if (value !== null) responseHeaders.set(name, value);
    }
    return new Response(upstream.body, { status: upstream.status, headers: responseHeaders });
  } catch {
    return new Response(null, { status: 502 });
  }
}

self.addEventListener('fetch', (event) => {
  const { request } = event;
  if (request.method !== 'GET') return;
  const url = new URL(request.url);
  if (url.origin !== entry.origin) return;

  if (url.pathname.startsWith(playlists.pathname)) {
    const id = /^([A-Za-z0-9_-]+)\.m3u8$/.exec(url.pathname.slice(playlists.pathname.length))?.[1];
    event.respondWith((async () => {
      const client = event.clientId ? await self.clients.get(event.clientId) : null;
      const manifest = id ? await requestFromPage(client, id, 'hls-manifest') : null;
      return manifest ? new Response(manifest, {
        headers: { 'Content-Type': 'application/vnd.apple.mpegurl', 'Cache-Control': 'no-store' },
      }) : new Response(null, { status: 404 });
    })());
    return;
  }

  if (url.pathname.startsWith(media.pathname)) {
    const id = url.pathname.slice(media.pathname.length);
    event.respondWith(/^[A-Za-z0-9_-]+$/.test(id)
      ? streamMedia(event, id)
      : new Response(null, { status: 404 }));
    return;
  }

  const isEntry = request.mode === 'navigate' && (url.href === scope || url.pathname === entry.pathname);
  // The browser or Pages can serve range requests for the example MP4.
  if (url.pathname.endsWith('/demo.mp4') && request.headers.has('Range')) return;
  if (!isEntry && !assetUrls.has(url.href)) return;
  event.respondWith((async () => {
    const cache = await caches.open(cacheName);
    return await cache.match(isEntry ? entry.href : request) || fetch(request);
  })());
});
