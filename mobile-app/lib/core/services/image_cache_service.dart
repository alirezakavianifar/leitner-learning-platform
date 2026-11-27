import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:crypto/crypto.dart';
import 'package:dio/dio.dart';
import 'package:flutter/foundation.dart' show kIsWeb;
import 'package:path/path.dart' as p;
import 'package:path_provider/path_provider.dart';

/// Persistent disk cache for remote image assets (course covers, banners,
/// avatars, and app branding logos).
///
/// Images are stored under [getApplicationSupportDirectory]/image_cache using
/// SHA-256 hashed filenames and atomic temporary-file writes so interrupted
/// downloads never leave corrupted files on disk.
class ImageCacheService {
  static const int defaultMaxCacheBytes = 150 * 1024 * 1024; // 150 MB
  static const Duration defaultMaxAge = Duration(days: 90);
  static const Set<String> _allowedExtensions = {
    '.png',
    '.jpg',
    '.jpeg',
    '.webp',
    '.gif',
  };

  final Dio _dio;
  final Future<Directory> Function()? _directoryProvider;
  final int maxCacheBytes;
  final Duration maxAge;

  final Map<String, Future<File?>> _inFlight = {};
  Directory? _cacheDir;
  Future<Directory?>? _initFuture;

  ImageCacheService({
    Dio? dio,
    Future<Directory> Function()? directoryProvider,
    this.maxCacheBytes = defaultMaxCacheBytes,
    this.maxAge = defaultMaxAge,
  })  : _dio = dio ??
            Dio(
              BaseOptions(
                connectTimeout: const Duration(seconds: 10),
                receiveTimeout: const Duration(seconds: 25),
                responseType: ResponseType.bytes,
                followRedirects: true,
                validateStatus: (status) => status != null && status >= 200 && status < 400,
                headers: const {'Accept': 'image/*,*/*;q=0.8'},
              ),
            ),
        _directoryProvider = directoryProvider;

  /// Eagerly resolves and creates the cache directory so subsequent synchronous
  /// lookups via [cacheFileForUrlSync] can hit disk on the very first frame.
  Future<Directory?> init() {
    if (kIsWeb) return Future.value(null);
    if (_cacheDir != null) return Future.value(_cacheDir);
    return _initFuture ??= _resolveCacheDirectory();
  }

  Future<Directory?> _resolveCacheDirectory() async {
    try {
      final provider = _directoryProvider;
      final dir = provider != null
          ? await provider()
          : Directory(p.join((await getApplicationSupportDirectory()).path, 'image_cache'));
      if (!await dir.exists()) {
        await dir.create(recursive: true);
      }
      _cacheDir = dir;
      return dir;
    } catch (_) {
      _initFuture = null;
      return null;
    }
  }

  /// Synchronously returns an existing cached file if [init] has completed and
  /// a non-empty file exists on disk; otherwise returns null.
  File? cacheFileForUrlSync(String url) {
    if (kIsWeb || _cacheDir == null || !_isHttpUrl(url)) return null;
    final file = File(p.join(_cacheDir!.path, _fileNameForUrl(url)));
    try {
      if (file.existsSync() && file.lengthSync() > 0) {
        return file;
      }
    } catch (_) {}
    return null;
  }

  /// Returns an existing non-empty cached file from disk if present, without
  /// issuing a network request.
  Future<File?> getCachedFile(String url) async {
    if (kIsWeb || !_isHttpUrl(url)) return null;
    final dir = await init();
    if (dir == null) return null;

    final file = File(p.join(dir.path, _fileNameForUrl(url)));
    try {
      if (await file.exists() && await file.length() > 0) {
        return file;
      }
    } catch (_) {}
    return null;
  }

  /// Returns the cached disk file for [url], downloading and persisting it if
  /// missing (or when [forceRefresh] is true). Deduplicates concurrent calls for
  /// the same URL.
  Future<File?> getOrFetch(String url, {bool forceRefresh = false}) async {
    if (kIsWeb || !_isHttpUrl(url)) return null;

    if (!forceRefresh) {
      final existing = await getCachedFile(url);
      if (existing != null) return existing;
    }

    final key = _cacheKey(url);
    final inflight = _inFlight[key];
    if (inflight != null && !forceRefresh) {
      return inflight;
    }

    final future = _fetchAndStore(url);
    _inFlight[key] = future;
    try {
      return await future;
    } finally {
      if (identical(_inFlight[key], future)) {
        _inFlight.remove(key);
      }
    }
  }

  /// Pre-populates the disk cache for [url] directly from a local [sourceFile]
  /// (for instance immediately after uploading a user avatar).
  Future<File?> seedFromFile(String url, File sourceFile) async {
    if (kIsWeb || !_isHttpUrl(url)) return null;
    try {
      if (!await sourceFile.exists() || await sourceFile.length() == 0) {
        return null;
      }
      final dir = await init();
      if (dir == null) return null;

      final target = File(p.join(dir.path, _fileNameForUrl(url)));
      final tmp = File('${target.path}.${DateTime.now().microsecondsSinceEpoch}.tmp');
      try {
        await sourceFile.copy(tmp.path);
        if (await target.exists()) {
          await target.delete();
        }
        return await tmp.rename(target.path);
      } catch (_) {
        if (await tmp.exists()) {
          try {
            await tmp.delete();
          } catch (_) {}
        }
        return null;
      }
    } catch (_) {
      return null;
    }
  }

  /// Removes a cached file from disk (e.g. if corrupted on decode).
  Future<void> invalidate(String url) async {
    if (kIsWeb || !_isHttpUrl(url)) return;
    final dir = await init();
    if (dir == null) return;
    final target = File(p.join(dir.path, _fileNameForUrl(url)));
    try {
      if (await target.exists()) {
        await target.delete();
      }
    } catch (_) {}
  }

  /// Removes stale or excess entries exceeding [maxAge] or [maxCacheBytes].
  Future<void> evictStaleEntries() async {
    if (kIsWeb) return;
    final dir = await init();
    if (dir == null) return;

    try {
      final now = DateTime.now();
      final entries = <({File file, DateTime modified, int size})>[];
      int totalBytes = 0;

      await for (final entity in dir.list(followLinks: false)) {
        if (entity is! File) continue;
        if (entity.path.endsWith('.tmp')) {
          try {
            await entity.delete();
          } catch (_) {}
          continue;
        }
        final stat = await entity.stat();
        if (now.difference(stat.modified) > maxAge) {
          try {
            await entity.delete();
          } catch (_) {}
          continue;
        }
        entries.add((file: entity, modified: stat.modified, size: stat.size));
        totalBytes += stat.size;
      }

      if (totalBytes > maxCacheBytes) {
        entries.sort((a, b) => a.modified.compareTo(b.modified));
        for (final entry in entries) {
          if (totalBytes <= maxCacheBytes) break;
          try {
            await entry.file.delete();
            totalBytes -= entry.size;
          } catch (_) {}
        }
      }
    } catch (_) {}
  }

  Future<File?> _fetchAndStore(String url) async {
    final dir = await init();
    if (dir == null) return null;

    final targetPath = p.join(dir.path, _fileNameForUrl(url));
    final tmpFile = File('$targetPath.${DateTime.now().microsecondsSinceEpoch}.tmp');

    try {
      final response = await _dio.get<List<int>>(
        url,
        options: Options(responseType: ResponseType.bytes),
      );

      final bytes = response.data;
      if (response.statusCode != 200 || bytes == null || bytes.isEmpty) {
        return null;
      }

      final contentType = (response.headers.value('content-type') ?? '').toLowerCase();
      if (_isNonImageContentType(contentType)) {
        return null;
      }

      await tmpFile.writeAsBytes(bytes, flush: true);
      final targetFile = File(targetPath);
      if (await targetFile.exists()) {
        await targetFile.delete();
      }
      final saved = await tmpFile.rename(targetPath);
      unawaited(evictStaleEntries());
      return saved;
    } catch (_) {
      if (await tmpFile.exists()) {
        try {
          await tmpFile.delete();
        } catch (_) {}
      }
      return null;
    }
  }

  static bool _isNonImageContentType(String contentType) {
    if (contentType.isEmpty) return false;
    if (contentType.startsWith('image/') || contentType.contains('octet-stream')) {
      return false;
    }
    return contentType.contains('text/html') ||
        contentType.contains('application/json') ||
        contentType.contains('text/plain') ||
        contentType.contains('application/xml');
  }

  static bool _isHttpUrl(String url) {
    return url.startsWith('http://') || url.startsWith('https://');
  }

  static String _cacheKey(String url) {
    return sha256.convert(utf8.encode(url)).toString();
  }

  static String _fileNameForUrl(String url) {
    final key = _cacheKey(url);
    final uri = Uri.tryParse(url);
    final rawExt = uri != null ? p.extension(uri.path).toLowerCase() : '';
    final safeExt = _allowedExtensions.contains(rawExt) ? rawExt : '.img';
    return '$key$safeExt';
  }
}
