import 'push_stub.dart' if (dart.library.js_interop) 'push_web.dart' as impl;
import 'push_types.dart';

export 'push_types.dart';

/// Web Push of the PWA. Everything here is a no-op outside the browser.
PushAvailability pushAvailability() => impl.availability();

/// This browser's current subscription, if it has one.
Future<BrowserPush?> currentPush() => impl.current();

/// Asks for permission (must run from a tap) and subscribes. Null if the user said no.
Future<BrowserPush?> subscribePush(String publicKey) => impl.subscribe(publicKey);

Future<void> unsubscribePush() => impl.unsubscribe();
