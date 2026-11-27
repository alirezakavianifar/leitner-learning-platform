import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_app/core/network/dio_client.dart';
import 'package:mobile_app/core/services/image_cache_service.dart';
import 'package:mobile_app/core/services/storage_service.dart';
import 'package:mobile_app/core/utils/image_url_resolver.dart';
import 'package:mobile_app/core/widgets/cached_app_image.dart';
import 'package:mobile_app/features/auth/presentation/widgets/user_avatar.dart';
import 'package:mobile_app/injection_container.dart' as di;

// Minimal valid 1x1 transparent PNG bytes
final Uint8List _valid1x1Png = base64Decode(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
);

class _FakeHttpAdapter implements HttpClientAdapter {
  int requestCount = 0;
  int statusCode = 200;
  String contentType = 'image/png';
  Uint8List? bodyBytes;
  Duration delay = Duration.zero;

  @override
  Future<ResponseBody> fetch(
    RequestOptions options,
    Stream<Uint8List>? requestStream,
    Future<void>? cancelFuture,
  ) async {
    requestCount++;
    if (delay > Duration.zero) {
      await Future.delayed(delay);
    }
    return ResponseBody.fromBytes(
      bodyBytes ?? _valid1x1Png,
      statusCode,
      headers: {
        Headers.contentTypeHeader: [contentType],
      },
    );
  }

  @override
  void close({bool force = false}) {}
}

class _StubStorageService implements StorageService {
  @override
  Future<void> deleteSecure(String key) async {}

  @override
  Future<String?> readSecure(String key) async => null;

  @override
  Future<void> writeSecure(String key, String value) async {}
}

void main() {
  late Directory tempDir;

  setUp(() async {
    tempDir = await Directory.systemTemp.createTemp('image_cache_test_');
    await di.sl.reset();
  });

  tearDown(() async {
    await di.sl.reset();
    if (await tempDir.exists()) {
      await tempDir.delete(recursive: true);
    }
  });

  group('ImageCacheService disk persistence tests', () {
    test('fetches once, writes atomically to disk, and serves offline from cache', () async {
      final adapter = _FakeHttpAdapter();
      final dio = Dio()..httpClientAdapter = adapter;
      final cacheDir = Directory('${tempDir.path}/cache');

      final service = ImageCacheService(
        dio: dio,
        directoryProvider: () async => cacheDir,
      );

      const url = 'https://api.rightlearn.ir/uploads/covers/course_1.png';
      final firstFile = await service.getOrFetch(url);
      expect(firstFile, isNotNull);
      expect(await firstFile!.exists(), isTrue);
      expect(adapter.requestCount, 1);

      // No leftover .tmp files
      final entries = cacheDir.listSync();
      expect(entries.where((e) => e.path.endsWith('.tmp')), isEmpty);

      // Synchronous lookup works immediately
      final syncHit = service.cacheFileForUrlSync(url);
      expect(syncHit, isNotNull);
      expect(syncHit!.path, firstFile.path);

      // Second fetch must not hit network even if adapter starts failing
      adapter.statusCode = 500;
      final secondFile = await service.getOrFetch(url);
      expect(secondFile?.path, firstFile.path);
      expect(adapter.requestCount, 1);
    });

    test('deduplicates concurrent fetches for identical URL', () async {
      final adapter = _FakeHttpAdapter()..delay = const Duration(milliseconds: 30);
      final dio = Dio()..httpClientAdapter = adapter;
      final cacheDir = Directory('${tempDir.path}/dedupe');

      final service = ImageCacheService(
        dio: dio,
        directoryProvider: () async => cacheDir,
      );

      const url = 'https://api.rightlearn.ir/uploads/banners/promo.png';
      final results = await Future.wait([
        service.getOrFetch(url),
        service.getOrFetch(url),
        service.getOrFetch(url),
      ]);

      expect(adapter.requestCount, 1);
      expect(results.every((f) => f != null && f.existsSync()), isTrue);
    });

    test('rejects HTML error pages and HTTP failures without caching garbage', () async {
      final adapter = _FakeHttpAdapter()
        ..statusCode = 200
        ..contentType = 'text/html; charset=utf-8'
        ..bodyBytes = Uint8List.fromList(utf8.encode('<html>Not found</html>'));
      final dio = Dio()..httpClientAdapter = adapter;
      final cacheDir = Directory('${tempDir.path}/reject_html');

      final service = ImageCacheService(
        dio: dio,
        directoryProvider: () async => cacheDir,
      );

      const htmlUrl = 'https://cdn.example.com/expired-image.jpg';
      final res = await service.getOrFetch(htmlUrl);
      expect(res, isNull);
      expect(await service.getCachedFile(htmlUrl), isNull);

      adapter
        ..statusCode = 404
        ..contentType = 'image/png'
        ..bodyBytes = Uint8List(0);
      expect(await service.getOrFetch('https://cdn.example.com/missing.png'), isNull);
    });

    test('seedFromFile pre-populates disk cache and invalidate removes entry', () async {
      final adapter = _FakeHttpAdapter()..statusCode = 500;
      final dio = Dio()..httpClientAdapter = adapter;
      final cacheDir = Directory('${tempDir.path}/seed');
      final service = ImageCacheService(
        dio: dio,
        directoryProvider: () async => cacheDir,
      );

      final localSource = File('${tempDir.path}/picked_avatar.png')
        ..writeAsBytesSync(_valid1x1Png);
      const avatarUrl = 'https://api.rightlearn.ir/uploads/avatars/avatar_user.png';

      final seeded = await service.seedFromFile(avatarUrl, localSource);
      expect(seeded, isNotNull);
      expect(seeded!.existsSync(), isTrue);

      final hit = await service.getOrFetch(avatarUrl);
      expect(hit?.path, seeded.path);
      expect(adapter.requestCount, 0);

      await service.invalidate(avatarUrl);
      expect(await service.getCachedFile(avatarUrl), isNull);
    });
  });

  group('resolveImageUrl normalization tests', () {
    test('resolves relative upload paths and upgrades rightlearn.ir http URLs to https', () {
      di.sl.registerSingleton<DioClient>(
        DioClient(
          dio: Dio(),
          storageService: _StubStorageService(),
          baseUrl: 'https://api.rightlearn.ir/api/v1',
        ),
      );

      expect(
        resolveImageUrl('/uploads/covers/sample.png'),
        'https://api.rightlearn.ir/uploads/covers/sample.png',
      );
      expect(
        resolveImageUrl('http://api.rightlearn.ir/uploads/avatars/a.png'),
        'https://api.rightlearn.ir/uploads/avatars/a.png',
      );
    });
  });

  group('CachedAppImage & UserAvatar widget tests', () {
    testWidgets('CachedAppImage renders cached file offline without fallback', (tester) async {
      final adapter = _FakeHttpAdapter()..statusCode = 500;
      final dio = Dio()..httpClientAdapter = adapter;
      final cacheDir = Directory('${tempDir.path}/widget_hit');
      final service = ImageCacheService(
        dio: dio,
        directoryProvider: () async => cacheDir,
      );
      const imageUrl = 'https://api.rightlearn.ir/uploads/covers/offline_cover.png';

      await tester.runAsync(() async {
        await service.init();
        final seedSource = File('${tempDir.path}/offline_cover.png')
          ..writeAsBytesSync(_valid1x1Png);
        await service.seedFromFile(imageUrl, seedSource);
      });

      await tester.pumpWidget(
        MaterialApp(
          home: Scaffold(
            body: CachedAppImage(
              imageUrl: imageUrl,
              cacheService: service,
              width: 80,
              height: 80,
              errorWidget: const Icon(Icons.broken_image),
            ),
          ),
        ),
      );

      expect(find.byType(Image), findsOneWidget);
      expect(find.byIcon(Icons.broken_image), findsNothing);
    });

    testWidgets('UserAvatar renders explicit Icons.person fallback on failed network load', (tester) async {
      final adapter = _FakeHttpAdapter()..statusCode = 404;
      final dio = Dio()..httpClientAdapter = adapter;
      final cacheDir = Directory('${tempDir.path}/avatar_fail');
      final service = ImageCacheService(
        dio: dio,
        directoryProvider: () async => cacheDir,
      );
      await tester.runAsync(() => service.init());
      di.sl.registerSingleton<ImageCacheService>(service);

      await tester.pumpWidget(
        const MaterialApp(
          home: Scaffold(
            body: UserAvatar(
              radius: 28,
              imageUrl: 'https://api.rightlearn.ir/uploads/avatars/missing.png',
              backgroundColor: Colors.blueGrey,
              fallbackIconColor: Colors.white,
            ),
          ),
        ),
      );

      await tester.pump();
      await tester.pump();

      expect(find.byIcon(Icons.person), findsOneWidget);
    });
  });
}
