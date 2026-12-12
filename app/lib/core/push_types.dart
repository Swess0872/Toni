/// Whether this browser can get push notifications from Toni.
enum PushAvailability {
  /// No Web Push here (old browser, native build, TV).
  unsupported,

  /// iPhone/iPad in Safari: push only works once Toni is added to the home screen.
  needsInstall,

  /// The user blocked notifications for Toni in the browser settings.
  denied,

  available,
}

/// A browser's push subscription, keys base64url as the API expects them.
class BrowserPush {
  const BrowserPush(this.endpoint, this.p256dh, this.auth);

  final String endpoint;
  final String p256dh;
  final String auth;

  Map<String, String> toJson() => {'endpoint': endpoint, 'p256dh': p256dh, 'auth': auth};
}
