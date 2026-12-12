{{flutter_js}}
{{flutter_build_config}}

// Without Flutter's own service worker: web/service-worker.js shows push
// notifications and caches nothing, so the app is never stale.
_flutter.loader.load();

if ('serviceWorker' in navigator) {
  navigator.serviceWorker.register('service-worker.js').catch(() => {});
}
