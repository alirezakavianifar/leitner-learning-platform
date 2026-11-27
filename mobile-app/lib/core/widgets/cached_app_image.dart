import 'dart:async';
import 'dart:io';

import 'package:flutter/foundation.dart' show kIsWeb;
import 'package:flutter/material.dart';
import 'package:mobile_app/core/services/image_cache_service.dart';
import 'package:mobile_app/core/utils/image_url_resolver.dart';
import 'package:mobile_app/injection_container.dart' as di;

/// Persistent image widget backed by [ImageCacheService] disk storage.
///
/// Renders cached files synchronously without network dependency, supports an
/// optional immediate [localFile] override (e.g. unsynced avatar), and falls back
/// cleanly to [errorWidget] without trapping transient load errors in RAM cache.
class CachedAppImage extends StatefulWidget {
  final String? imageUrl;
  final File? localFile;
  final double? width;
  final double? height;
  final BoxFit fit;
  final AlignmentGeometry alignment;
  final BorderRadius? borderRadius;
  final bool isCircular;
  final Widget? placeholder;
  final Widget? errorWidget;
  final ImageCacheService? cacheService;

  const CachedAppImage({
    super.key,
    required this.imageUrl,
    this.localFile,
    this.width,
    this.height,
    this.fit = BoxFit.cover,
    this.alignment = Alignment.center,
    this.borderRadius,
    this.isCircular = false,
    this.placeholder,
    this.errorWidget,
    this.cacheService,
  });

  @override
  State<CachedAppImage> createState() => _CachedAppImageState();
}

class _CachedAppImageState extends State<CachedAppImage> {
  File? _diskFile;
  bool _isLoading = false;
  bool _failed = false;
  int _requestId = 0;

  ImageCacheService? get _resolvedCacheService {
    if (widget.cacheService != null) return widget.cacheService;
    try {
      if (di.sl.isRegistered<ImageCacheService>()) {
        return di.sl<ImageCacheService>();
      }
    } catch (_) {}
    return null;
  }

  @override
  void initState() {
    super.initState();
    _loadImage();
  }

  @override
  void didUpdateWidget(covariant CachedAppImage oldWidget) {
    super.didUpdateWidget(oldWidget);
    final urlChanged = oldWidget.imageUrl != widget.imageUrl;
    final fileChanged = oldWidget.localFile?.path != widget.localFile?.path;
    final retryNeeded = _failed && _diskFile == null;
    if (urlChanged || fileChanged || retryNeeded) {
      _loadImage();
    }
  }

  void _loadImage() {
    _requestId++;
    final currentReq = _requestId;

    // 1. Prefer valid local file override (e.g. locally picked avatar before/after sync)
    final local = widget.localFile;
    if (local != null) {
      try {
        if (local.existsSync() && local.lengthSync() > 0) {
          _diskFile = local;
          _isLoading = false;
          _failed = false;
          return;
        }
      } catch (_) {}
    }

    final resolved = resolveImageUrl(widget.imageUrl);
    if (resolved == null ||
        resolved.isEmpty ||
        (!resolved.startsWith('http://') && !resolved.startsWith('https://'))) {
      _diskFile = null;
      _isLoading = false;
      _failed = resolved == null || resolved.isEmpty;
      return;
    }

    if (kIsWeb) {
      _diskFile = null;
      _isLoading = false;
      _failed = false;
      return;
    }

    final cache = _resolvedCacheService;
    if (cache == null) {
      _diskFile = null;
      _isLoading = false;
      _failed = false;
      return;
    }

    // 2. Synchronous disk-hit path avoids loading flash on cached images
    final syncHit = cache.cacheFileForUrlSync(resolved);
    if (syncHit != null) {
      _diskFile = syncHit;
      _isLoading = false;
      _failed = false;
      return;
    }

    // 3. Asynchronous disk check / network fetch into persistent cache
    _diskFile = null;
    _isLoading = true;
    _failed = false;

    cache.getOrFetch(resolved).then((fetched) {
      if (!mounted || currentReq != _requestId) return;
      setState(() {
        _diskFile = fetched;
        _isLoading = false;
        _failed = fetched == null;
      });
    });
  }

  Widget _wrapClip(Widget child) {
    if (widget.isCircular) {
      return ClipOval(child: child);
    }
    if (widget.borderRadius != null) {
      return ClipRRect(borderRadius: widget.borderRadius!, child: child);
    }
    return child;
  }

  Widget _buildError() {
    return widget.errorWidget ??
        SizedBox(width: widget.width, height: widget.height);
  }

  @override
  Widget build(BuildContext context) {
    final resolved = resolveImageUrl(widget.imageUrl);

    if (_diskFile != null) {
      return _wrapClip(
        Image.file(
          _diskFile!,
          width: widget.width,
          height: widget.height,
          fit: widget.fit,
          alignment: widget.alignment,
          gaplessPlayback: true,
          errorBuilder: (_, __, ___) {
            if (resolved != null &&
                widget.localFile?.path != _diskFile?.path &&
                _resolvedCacheService != null) {
              unawaited(_resolvedCacheService!.invalidate(resolved));
            }
            return _buildError();
          },
        ),
      );
    }

    if (resolved != null && resolved.startsWith('assets/')) {
      return _wrapClip(
        Image.asset(
          resolved,
          width: widget.width,
          height: widget.height,
          fit: widget.fit,
          alignment: widget.alignment,
          errorBuilder: (_, __, ___) => _buildError(),
        ),
      );
    }

    if (resolved != null && resolved.startsWith('file://')) {
      final path = resolved.substring('file://'.length);
      return _wrapClip(
        Image.file(
          File(path),
          width: widget.width,
          height: widget.height,
          fit: widget.fit,
          alignment: widget.alignment,
          errorBuilder: (_, __, ___) => _buildError(),
        ),
      );
    }

    // Web or test-without-DI fallback
    if (resolved != null &&
        (resolved.startsWith('http://') || resolved.startsWith('https://')) &&
        (kIsWeb || _resolvedCacheService == null)) {
      return _wrapClip(
        Image.network(
          resolved,
          width: widget.width,
          height: widget.height,
          fit: widget.fit,
          alignment: widget.alignment,
          errorBuilder: (_, __, ___) => _buildError(),
        ),
      );
    }

    if (_isLoading && widget.placeholder != null) {
      return _wrapClip(widget.placeholder!);
    }

    return _wrapClip(_buildError());
  }
}
