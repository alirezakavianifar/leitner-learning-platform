import 'package:flutter/material.dart';
import 'package:mobile_app/app/theme.dart';
import 'package:mobile_app/core/localization/app_localizations.dart';
import 'package:mobile_app/core/services/payment_provider.dart';
import 'package:mobile_app/features/courses/domain/entities/course.dart';
import 'package:mobile_app/features/courses/domain/entities/course_package.dart';
import 'package:mobile_app/injection_container.dart';

/// Shared helper to initiate flavor-appropriate course & package purchases
/// with consistent loading indicators, store-install dialogs, and feedback.
class CoursePurchaseHelper {
  static String formatPrice(double price, BuildContext context) {
    final loc = AppLocalizations.of(context);
    if (price == 0) {
      return loc.free;
    }
    final formattedNumber = price.toStringAsFixed(0).replaceAllMapped(
          RegExp(r'(\d{1,3})(?=(\d{3})+(?!\d))'),
          (Match m) => '${m[1]},',
        );
    return '$formattedNumber ${loc.toman}';
  }

  static Future<void> purchaseCourse(
    BuildContext context,
    Course course, {
    VoidCallback? onSuccess,
  }) async {
    await _initiatePurchase(
      context,
      isPackage: false,
      itemId: course.id,
      sku: course.bazaarSku,
      title: course.title,
      onSuccess: onSuccess,
    );
  }

  static Future<void> purchasePackage(
    BuildContext context,
    CoursePackage package, {
    VoidCallback? onSuccess,
  }) async {
    await _initiatePurchase(
      context,
      isPackage: true,
      itemId: package.id,
      sku: package.bazaarSku,
      title: package.title,
      onSuccess: onSuccess,
    );
  }

  static Future<void> _initiatePurchase(
    BuildContext context, {
    required bool isPackage,
    required String itemId,
    String? sku,
    required String title,
    VoidCallback? onSuccess,
  }) async {
    final config = sl<AppConfig>();
    final loc = AppLocalizations.of(context);

    if (config.isStore) {
      await showDialog(
        context: context,
        builder: (ctx) => AlertDialog(
          backgroundColor: AppColors.surface,
          title: Text(
            isPackage ? loc.translate('bundle_badge') : loc.translate('purchase_course_title'),
            style: TextStyle(color: AppColors.textPrimary),
          ),
          content: Text(
            loc.translate('iap_not_supported_desc'),
            style: TextStyle(color: AppColors.textSecondary),
          ),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(ctx),
              child: Text(loc.cancel, style: TextStyle(color: AppColors.textSecondary)),
            ),
            ElevatedButton(
              style: ElevatedButton.styleFrom(backgroundColor: AppColors.primary),
              onPressed: () => Navigator.pop(ctx),
              child: Text(loc.translate('visit_website')),
            ),
          ],
        ),
      );
      return;
    }

    final provider = sl<PaymentProvider>();

    showDialog(
      context: context,
      useRootNavigator: true,
      barrierDismissible: false,
      builder: (_) => Center(
        child: CircularProgressIndicator(color: AppColors.primary),
      ),
    );

    final success = isPackage
        ? await provider.purchasePackage(itemId, sku: sku)
        : await provider.purchaseCourse(itemId, sku: sku);

    if (context.mounted) {
      Navigator.of(context, rootNavigator: true).pop();
    }
    if (!context.mounted) return;

    if (provider is DirectPaymentProvider) {
      ScaffoldMessenger.of(context).showSnackBar(
        SnackBar(
          content: Text(
            success ? loc.translate('redirecting_to_gateway') : loc.translate('purchase_failed'),
          ),
          backgroundColor: success ? AppColors.primary : AppColors.error,
        ),
      );
      return;
    }

    if (success) {
      final successKey = isPackage ? 'bundle_unlocked_success' : 'course_unlocked_success';
      ScaffoldMessenger.of(context).showSnackBar(
        SnackBar(
          content: Text(loc.translate(successKey).replaceAll('{title}', title)),
          backgroundColor: AppColors.courseDownloaded,
        ),
      );
      onSuccess?.call();
      return;
    }

    if (provider is BazaarPaymentProvider) {
      if (provider.lastPurchaseWasCancelled) {
        _showCancelledSnackBar(context, loc);
        return;
      }
      if (provider.lastErrorWasBazaarNotInstalled) {
        await _showStoreNotInstalledDialog(
          context,
          title: loc.translate('bazaar_not_installed'),
          description: loc.translate('bazaar_not_installed_desc'),
          cancelLabel: loc.cancel,
        );
        return;
      }
    } else if (provider is MyketPaymentProvider) {
      if (provider.lastPurchaseWasCancelled) {
        _showCancelledSnackBar(context, loc);
        return;
      }
      if (provider.lastErrorWasMyketNotInstalled) {
        await _showStoreNotInstalledDialog(
          context,
          title: loc.translate('myket_not_installed'),
          description: loc.translate('myket_not_installed_desc'),
          cancelLabel: loc.cancel,
        );
        return;
      }
    }

    ScaffoldMessenger.of(context).showSnackBar(
      SnackBar(
        content: Text(loc.translate('purchase_failed')),
        backgroundColor: AppColors.error,
      ),
    );
  }

  static void _showCancelledSnackBar(BuildContext context, AppLocalizations loc) {
    ScaffoldMessenger.of(context).showSnackBar(
      SnackBar(
        content: Text(loc.translate('payment_cancelled')),
        backgroundColor: Colors.orange.shade700,
      ),
    );
  }

  static Future<void> _showStoreNotInstalledDialog(
    BuildContext context, {
    required String title,
    required String description,
    required String cancelLabel,
  }) async {
    await showDialog(
      context: context,
      builder: (ctx) => AlertDialog(
        backgroundColor: AppColors.surface,
        title: Text(title, style: TextStyle(color: AppColors.textPrimary)),
        content: Text(description, style: TextStyle(color: AppColors.textSecondary)),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(ctx),
            child: Text(cancelLabel, style: TextStyle(color: AppColors.textSecondary)),
          ),
        ],
      ),
    );
  }
}
