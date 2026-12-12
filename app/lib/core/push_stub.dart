import 'push_types.dart';

PushAvailability availability() => PushAvailability.unsupported;
Future<BrowserPush?> current() async => null;
Future<BrowserPush?> subscribe(String publicKey) async => null;
Future<void> unsubscribe() async {}
