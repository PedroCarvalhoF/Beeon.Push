// Para integrar a um Blazor PWA, inclua os handlers no worker já registrado do Beeon.
self.addEventListener('push', event => {
  let data;
  try { data = event.data?.json(); } catch { data = null; }
  const options = {
    body: data?.body || 'Há uma nova mensagem na central.',
    icon: '/icon-192.png',
    tag: data?.id || 'beeon',
    data: { id: data?.id }
  };
  event.waitUntil(self.registration.showNotification(data?.title || 'Beeon Push', options));
});
self.addEventListener('notificationclick', event => {
  event.notification.close();
  event.waitUntil((async () => {
    const list = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    const target = list.find(w => new URL(w.url).origin === self.location.origin);
    if (target) {
      target.postMessage({ type: 'refresh' });
      return target.focus();
    }
    return self.clients.openWindow('/');
  })());
});
