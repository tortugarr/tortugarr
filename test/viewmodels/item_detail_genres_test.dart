import 'package:flutter_test/flutter_test.dart';
import 'package:get_it/get_it.dart';
import 'package:jellyfin_preference/jellyfin_preference.dart';
import 'package:mocktail/mocktail.dart';
import 'package:moonfin/data/repositories/item_mutation_repository.dart';
import 'package:moonfin/data/repositories/mdblist_repository.dart';
import 'package:moonfin/data/repositories/tmdb_repository.dart';
import 'package:moonfin/data/services/plugin_sync_service.dart';
import 'package:moonfin/data/viewmodels/item_detail_view_model.dart';
import 'package:moonfin/preference/user_preferences.dart';
import 'package:server_core/server_core.dart';
import 'package:shared_preferences/shared_preferences.dart';

class _Client extends Mock implements MediaServerClient {}

class _ItemsApi extends Mock implements ItemsApi {}

class _PluginSyncService extends Mock implements PluginSyncService {}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  group('ItemDetailViewModel.genresWithFallback', () {
    test("keeps the item's own genres", () {
      expect(
        ItemDetailViewModel.genresWithFallback(['Action', 'Comedy'], ['Drama']),
        ['Action', 'Comedy'],
      );
    });

    test("falls back to the series' genres when the item has none", () {
      expect(
        ItemDetailViewModel.genresWithFallback([], ['Science Fiction', 'Action', 'Comedy']),
        ['Science Fiction', 'Action', 'Comedy'],
      );
    });

    test('blank names do not count as genres', () {
      expect(
        ItemDetailViewModel.genresWithFallback(['  ', ''], [' Documentary ']),
        ['Documentary'],
      );
    });

    test('empty when neither has any', () {
      expect(ItemDetailViewModel.genresWithFallback([], []), isEmpty);
    });
  });

  group('a page without genres of its own', () {
    late _Client client;
    late _ItemsApi itemsApi;

    setUp(() async {
      await GetIt.instance.reset();
      SharedPreferences.setMockInitialValues({});
      final store = PreferenceStore();
      await store.init();
      GetIt.instance.registerSingleton<UserPreferences>(UserPreferences(store));
      final pluginSync = _PluginSyncService();
      when(() => pluginSync.seerrAvailable).thenReturn(false);
      when(() => pluginSync.pluginAvailable).thenReturn(false);
      GetIt.instance.registerSingleton<PluginSyncService>(pluginSync);

      client = _Client();
      itemsApi = _ItemsApi();
      when(() => client.itemsApi).thenReturn(itemsApi);
      when(() => client.baseUrl).thenReturn('http://server');
      when(() => itemsApi.getItem('series-1', mediaSourceId: any(named: 'mediaSourceId'))).thenAnswer(
        (_) async => {
          'Id': 'series-1',
          'Type': 'Series',
          'Name': 'Blue Planet III',
          'Genres': ['Documentary'],
        },
      );
    });

    tearDown(() => GetIt.instance.reset());

    Future<ItemDetailViewModel> loaded(Map<String, dynamic> item) async {
      when(() => itemsApi.getItem(item['Id'] as String, mediaSourceId: any(named: 'mediaSourceId')))
          .thenAnswer((_) async => item);
      final tmdb = TmdbRepository(client);
      final vm = ItemDetailViewModel(
        itemId: item['Id'] as String,
        client: client,
        mutations: ItemMutationRepository(client),
        mdbListRepository: MdbListRepository(client, tmdb),
        tmdbRepository: tmdb,
      );
      await vm.load();
      for (var i = 0; i < 100 && vm.genres.isEmpty; i++) {
        await Future<void>.delayed(const Duration(milliseconds: 5));
      }
      return vm;
    }

    test("an episode shows its series' genres", () async {
      final vm = await loaded({
        'Id': 'ep-5',
        'Type': 'Episode',
        'Name': 'The Deep',
        'SeriesId': 'series-1',
        'ParentIndexNumber': 1,
        'IndexNumber': 5,
      });
      expect(vm.genres, ['Documentary']);
    });

    test("a season shows its series' genres", () async {
      final vm = await loaded({
        'Id': 'season-1',
        'Type': 'Season',
        'Name': 'Season 1',
        'SeriesId': 'series-1',
        'IndexNumber': 1,
      });
      expect(vm.genres, ['Documentary']);
    });

    test('an episode with genres keeps its own and does not ask for the series', () async {
      final vm = await loaded({
        'Id': 'ep-6',
        'Type': 'Episode',
        'Name': 'Future Seas',
        'SeriesId': 'series-1',
        'Genres': ['Nature'],
      });
      expect(vm.genres, ['Nature']);
      verifyNever(() => itemsApi.getItem('series-1', mediaSourceId: any(named: 'mediaSourceId')));
    });
  });
}
