// Toni's service worker: shows push notifications and brings Toni to the front on a tap.
// It caches nothing (nginx sends every file with no-cache), so the app is never stale.
// It also clears what older versions left behind: the Blazor PWA and Flutter's own
// service worker kept cached copies of the app.
self.addEventListener('install', () => self.skipWaiting());

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    const keys = await caches.keys();
    await Promise.all(keys.map((key) => caches.delete(key)));
    await self.clients.claim();
    // Tabs that may still show a cached old app reload once.
    if (keys.length > 0) {
      const tabs = await self.clients.matchAll({ type: 'window' });
      tabs.forEach((tab) => tab.navigate(tab.url));
    }
  })());
});

// Payload from the API (PushService): { title, body, tag, url }.
self.addEventListener('push', (event) => {
  let note = {};
  try {
    note = event.data ? event.data.json() : {};
  } catch (_) {
    note = { body: event.data ? event.data.text() : '' };
  }
  event.waitUntil(self.registration.showNotification(note.title || 'Toni', {
    body: note.body || '',
    tag: note.tag,
    renotify: Boolean(note.tag),
    icon: 'icons/toni-192.png',
    data: { url: note.url || '/' },
  }));
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  const url = new URL((event.notification.data && event.notification.data.url) || '/', self.registration.scope).href;
  event.waitUntil((async () => {
    const tabs = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    for (const tab of tabs) {
      if ('focus' in tab) return tab.focus();
    }
    return self.clients.openWindow(url);
  })());
});
