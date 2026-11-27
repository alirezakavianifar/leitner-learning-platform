import 'dart:io';

import 'package:flutter/material.dart';
import 'package:mobile_app/core/widgets/cached_app_image.dart';

/// Circular user avatar widget backed by [CachedAppImage] with an explicit
/// fallback person icon so failed network loads never render a blank circle.
class UserAvatar extends StatelessWidget {
  final double radius;
  final String? imageUrl;
  final File? localFile;
  final Color backgroundColor;
  final Color fallbackIconColor;

  const UserAvatar({
    super.key,
    required this.radius,
    this.imageUrl,
    this.localFile,
    required this.backgroundColor,
    required this.fallbackIconColor,
  });

  @override
  Widget build(BuildContext context) {
    final diameter = radius * 2;
    final fallback = Container(
      width: diameter,
      height: diameter,
      decoration: BoxDecoration(
        shape: BoxShape.circle,
        color: backgroundColor,
      ),
      alignment: Alignment.center,
      child: Icon(
        Icons.person,
        size: radius,
        color: fallbackIconColor,
      ),
    );

    final hasLocal = localFile != null && localFile!.existsSync();
    final hasUrl = imageUrl != null && imageUrl!.trim().isNotEmpty;
    if (!hasLocal && !hasUrl) {
      return fallback;
    }

    return SizedBox(
      width: diameter,
      height: diameter,
      child: DecoratedBox(
        decoration: BoxDecoration(
          shape: BoxShape.circle,
          color: backgroundColor,
        ),
        child: CachedAppImage(
          imageUrl: imageUrl,
          localFile: localFile,
          width: diameter,
          height: diameter,
          fit: BoxFit.cover,
          isCircular: true,
          placeholder: fallback,
          errorWidget: fallback,
        ),
      ),
    );
  }
}
