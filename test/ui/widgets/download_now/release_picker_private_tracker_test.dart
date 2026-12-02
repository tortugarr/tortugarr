import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:moonfin/data/services/download/prowlarr_search_client.dart';
import 'package:moonfin/data/services/tortugarr/tortugarr_plugin_client.dart';
import 'package:moonfin/l10n/app_localizations.dart';
import 'package:moonfin/ui/widgets/download_now/plugin_download_flow.dart';
import 'package:moonfin/ui/widgets/download_now/release_picker_dialog.dart';
import 'package:moonfin/util/app_l10n.dart';

/// 2026-12-03: a release from a private tracker carries a warning in the list,
/// so nobody spends the account's ratio on it by mistake.
void main() {
  ProwlarrRelease r(String title, {bool private = false}) => ProwlarrRelease(
    guid: title,
    title: title,
    size: 8 << 30,
    indexerId: private ? 11 : 1,
    indexer: private ? 'Private (Prowlarr)' : 'Public (Prowlarr)',
    seeders: 10,
    protocol: 'torrent',
    privateTracker: private,
  );

  testWidgets('only the private-tracker release shows the warning', (tester) async {
    tester.view.physicalSize = const Size(1920, 1080);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(
      localizationsDelegates: AppLocalizations.localizationsDelegates,
      supportedLocales: AppLocalizations.supportedLocales,
      home: Builder(
        builder: (context) => Scaffold(
          body: ElevatedButton(
            onPressed: () => showReleaseListDialog(context, title: 'Show', releases: [
              r('Show.S01.1080p.WEB-DL-PUB'),
              r('Show.S01.NORDiC.1080p.WEB-DL-PRIV', private: true),
            ]),
            child: const Text('open'),
          ),
        ),
      ),
    ));
    await tester.tap(find.text('open'));
    await tester.pumpAndSettle();

    final warning = find.text(appL10n().tgPrivateTrackerWarning);
    expect(warning, findsOneWidget);
    expect(find.byIcon(Icons.warning_amber_rounded), findsOneWidget);

    // The warning sits in the private release's row, not the public one's.
    Finder rowOf(String title) => find.ancestor(of: find.text(title), matching: find.byType(Column)).first;
    expect(find.descendant(of: rowOf('Show.S01.NORDiC.1080p.WEB-DL-PRIV'), matching: warning), findsOneWidget);
    expect(find.descendant(of: rowOf('Show.S01.1080p.WEB-DL-PUB'), matching: warning), findsNothing);
  });

  test("the plugin's privateTracker reaches the picker; older plugins mean public", () {
    final base = <String, dynamic>{'guid': 'g', 'indexerId': 11, 'indexer': 'x', 'title': 't', 'size': 1};
    expect(asPickerRelease(TortugarrRelease.fromJson({...base, 'privateTracker': true})).privateTracker, isTrue);
    expect(asPickerRelease(TortugarrRelease.fromJson(base)).privateTracker, isFalse);
  });
}
