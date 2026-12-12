import 'dart:convert';
import 'dart:js_interop';
import 'dart:js_interop_unsafe';
import 'dart:typed_data';

import 'package:web/web.dart' as web;

import 'push_types.dart';

final _apple = RegExp('iPhone|iPad|iPod');

bool get _supported =>
    globalContext.has('PushManager') && globalContext.has('Notification') && web.window.navigator.has('serviceWorker');

/// iPadOS reports itself as a Mac; the touch screen gives it away.
bool get _ios {
  final nav = web.window.navigator;
  return _apple.hasMatch(nav.userAgent) || (nav.userAgent.contains('Macintosh') && nav.maxTouchPoints > 1);
}

bool get _standalone => web.window.matchMedia('(display-mode: standalone)').matches;

PushAvailability availability() {
  if (_ios && !_standalone) return PushAvailability.needsInstall;
  if (!_supported) return PushAvailability.unsupported;
  if (web.Notification.permission == 'denied') return PushAvailability.denied;
  return PushAvailability.available;
}

Future<web.ServiceWorkerRegistration?> _registration() async {
  if (!_supported) return null;
  return web.window.navigator.serviceWorker.getRegistration().toDart;
}

Future<BrowserPush?> current() async {
  final reg = await _registration();
  if (reg == null) return null;
  final sub = await reg.pushManager.getSubscription().toDart;
  return sub == null ? null : _toPush(sub);
}

Future<BrowserPush?> subscribe(String publicKey) async {
  if (!_supported) return null;
  // First, while the tap still counts as a user gesture (Safari insists).
  final permission = (await web.Notification.requestPermission().toDart).toDart;
  if (permission != 'granted') return null;
  // Normally registered by flutter_bootstrap.js; register it here if that did not happen.
  final sw = web.window.navigator.serviceWorker;
  if (await sw.getRegistration().toDart == null) await sw.register('service-worker.js'.toJS).toDart;
  final reg = await sw.ready.toDart.timeout(const Duration(seconds: 15));
  final key = _decode(publicKey);
  var existing = await reg.pushManager.getSubscription().toDart;
  // Made with another server key (e.g. the keys were generated again): the server's
  // messages would be refused, and Chrome refuses a second key. Start over.
  if (existing != null && !_sameKey(existing, key)) {
    await existing.unsubscribe().toDart;
    existing = null;
  }
  final sub = existing ??
      await reg.pushManager
          .subscribe(web.PushSubscriptionOptionsInit(userVisibleOnly: true, applicationServerKey: key.toJS))
          .toDart;
  return _toPush(sub);
}

Future<void> unsubscribe() async {
  final reg = await _registration();
  final sub = reg == null ? null : await reg.pushManager.getSubscription().toDart;
  if (sub != null) await sub.unsubscribe().toDart;
}

BrowserPush _toPush(web.PushSubscription sub) {
  String key(String name) {
    final buffer = sub.getKey(name);
    return buffer == null ? '' : base64Url.encode(buffer.toDart.asUint8List()).replaceAll('=', '');
  }

  return BrowserPush(sub.endpoint, key('p256dh'), key('auth'));
}

bool _sameKey(web.PushSubscription sub, Uint8List key) {
  final had = sub.options.applicationServerKey?.toDart.asUint8List();
  if (had == null) return true; // the browser does not tell; keep it
  if (had.length != key.length) return false;
  for (var i = 0; i < key.length; i++) {
    if (had[i] != key[i]) return false;
  }
  return true;
}

Uint8List _decode(String base64url) => base64Url.decode(base64Url.normalize(base64url));
