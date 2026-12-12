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
  final reg = await web.window.navigator.serviceWorker.ready.toDart.timeout(const Duration(seconds: 15));
  final existing = await reg.pushManager.getSubscription().toDart;
  final sub = existing ??
      await reg.pushManager
          .subscribe(web.PushSubscriptionOptionsInit(userVisibleOnly: true, applicationServerKey: _decode(publicKey).toJS))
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

Uint8List _decode(String base64url) => base64Url.decode(base64Url.normalize(base64url));
