// Minimal service worker: it makes Asterly installable as an app (Edge/Chrome "Install Asterly").
// It caches nothing on purpose: the UI talks to a local API, so an offline copy would only show stale state.
self.addEventListener('install', () => self.skipWaiting())
self.addEventListener('activate', (event) => event.waitUntil(self.clients.claim()))
