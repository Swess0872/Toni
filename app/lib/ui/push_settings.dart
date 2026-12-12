import 'package:flutter/material.dart';
import 'package:provider/provider.dart';

import '../core/api.dart';
import '../core/push.dart';
import '../core/store.dart';
import 'theme.dart';
import 'widgets.dart';

/// Push kinds as the API names them, with what the switch says.
const pushKinds = [
  ('abstimmung', 'Neue Abstimmung'),
  ('erinnerung', 'Abstimmung endet bald und du hast noch nicht abgestimmt'),
  ('ergebnis', 'Ergebnis einer Abstimmung'),
  ('strich', 'Du hast direkt einen Strich bekommen'),
  ('monat', 'Toni des Monats'),
];

/// Notifications on this device: switch on/off and choose what to get.
/// Shows nothing where the browser or the server offers no Web Push.
class PushSettings extends StatefulWidget {
  const PushSettings({super.key});

  @override
  State<PushSettings> createState() => _PushSettingsState();
}

class _PushSettingsState extends State<PushSettings> {
  final _availability = pushAvailability();
  bool _loading = true;
  String? _key;
  bool _on = false;
  bool _busy = false;
  List<String> _muted = [];
  String? _note;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    final store = context.read<ToniStore>();
    try {
      _key = await store.pushKey();
      if (_key != null && _availability == PushAvailability.available) {
        _on = await currentPush() != null;
        if (_on) _muted = await store.pushMuted();
      }
    } on ApiException {
      _key = null;
    }
    if (mounted) setState(() => _loading = false);
  }

  Future<void> _enable() async {
    final store = context.read<ToniStore>();
    setState(() {
      _busy = true;
      _note = null;
    });
    // Errors show here, not in a snackbar: on a phone this sheet covers the snackbar.
    String? note;
    var on = false;
    try {
      on = await store.enablePush(_key!);
      if (on) _muted = await store.pushMuted();
      if (!on) {
        note = 'Benachrichtigungen sind nicht erlaubt. Kam keine Abfrage, erlaube sie in den '
            'Website-Einstellungen des Browsers (Chrome: Schloss bzw. Regler links neben der Adresse '
            '→ Berechtigungen → Benachrichtigungen) und tippe dann nochmals.';
      }
    } on ApiException catch (e) {
      note = e.message;
    }
    if (!mounted) return;
    setState(() {
      _busy = false;
      _on = on;
      _note = note;
    });
  }

  Future<void> _disable() async {
    final store = context.read<ToniStore>();
    setState(() => _busy = true);
    final ok = await guarded(context, store.disablePush);
    if (!mounted) return;
    setState(() {
      _busy = false;
      if (ok) _on = false;
    });
  }

  Future<void> _toggle(String kind, bool want) async {
    final store = context.read<ToniStore>();
    final before = _muted;
    final next = want ? [for (final k in _muted) if (k != kind) k] : [..._muted, kind];
    setState(() => _muted = next);
    final ok = await guarded(context, () => store.setPushMuted(next));
    if (!ok && mounted) setState(() => _muted = before);
  }

  @override
  Widget build(BuildContext context) {
    final t = context.t;
    if (t.tv || _loading || _key == null || _availability == PushAvailability.unsupported) return const SizedBox();

    Widget hint(String text) => Container(
          padding: const EdgeInsets.all(11),
          decoration: BoxDecoration(color: t.bg, border: Border.all(color: t.line), borderRadius: BorderRadius.circular(11)),
          child: Text(text, style: t.body(size: 13, color: t.dim, height: 1.4)),
        );

    final body = switch (_availability) {
      PushAvailability.needsInstall => hint(
          'Auf dem iPhone gibt es Benachrichtigungen nur in der installierten App: '
          'in Safari auf Teilen tippen, «Zum Home-Bildschirm», dann Toni von dort öffnen.'),
      PushAvailability.denied => hint(
          'Benachrichtigungen sind für Toni blockiert. Erlaube sie in den Einstellungen des Browsers '
          '(iPhone: Einstellungen → Mitteilungen → Toni).'),
      _ when !_on => Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
          Btn(
            variant: BtnVariant.ghost,
            full: true,
            icon: Icons.notifications_active_outlined,
            onPressed: _busy ? null : _enable,
            child: Text(_busy ? 'Wird aktiviert …' : 'Benachrichtigungen aktivieren'),
          ),
          if (_note != null)
            Padding(padding: const EdgeInsets.only(top: 8), child: Text(_note!, style: t.body(size: 13, color: t.neinText))),
        ]),
      _ => Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
          for (final (kind, label) in pushKinds)
            SwitchListTile(
              contentPadding: EdgeInsets.zero,
              dense: true,
              value: !_muted.contains(kind),
              onChanged: _busy ? null : (v) => _toggle(kind, v),
              title: Text(label, style: t.body(size: 14)),
            ),
          const SizedBox(height: 6),
          Btn(
            variant: BtnVariant.ghost,
            size: BtnSize.sm,
            icon: Icons.notifications_off_outlined,
            onPressed: _busy ? null : _disable,
            child: const Text('Auf diesem Gerät ausschalten'),
          ),
        ]),
    };

    return Container(
      padding: const EdgeInsets.only(top: 20),
      margin: const EdgeInsets.only(bottom: 20),
      decoration: BoxDecoration(border: Border(top: BorderSide(color: t.line))),
      child: Field(label: 'Benachrichtigungen', hint: 'auf diesem Gerät', child: body),
    );
  }
}
