import 'package:mobile_app/core/localization/app_localizations.dart';
import 'package:mobile_app/features/courses/domain/entities/course.dart';
import 'package:mobile_app/features/courses/domain/entities/course_package.dart';
import 'package:mobile_app/core/utils/search_helper.dart';

/// Shared matching helpers for courses and packages across CoursesScreen and CourseSearchScreen.
class CourseSearchMatcher {
  static bool matchesCourse(
    Course course,
    String query, {
    AppLocalizations? loc,
  }) {
    final trimmed = query.trim();
    if (trimmed.isEmpty) return true;

    if (SearchHelper.fuzzyMatch(course.title, trimmed)) return true;
    if (course.description != null &&
        course.description!.trim().isNotEmpty &&
        SearchHelper.fuzzyMatch(course.description!, trimmed)) {
      return true;
    }
    if (course.category != null && course.category!.trim().isNotEmpty) {
      if (SearchHelper.fuzzyMatch(course.category!, trimmed)) return true;
      if (loc != null) {
        final localizedCategory = loc.translate(course.category!);
        if (localizedCategory != course.category &&
            SearchHelper.fuzzyMatch(localizedCategory, trimmed)) {
          return true;
        }
      }
    }
    return false;
  }

  static bool matchesPackage(
    CoursePackage package,
    String query, {
    AppLocalizations? loc,
  }) {
    final trimmed = query.trim();
    if (trimmed.isEmpty) return true;

    if (SearchHelper.fuzzyMatch(package.title, trimmed)) return true;
    if (package.description != null &&
        package.description!.trim().isNotEmpty &&
        SearchHelper.fuzzyMatch(package.description!, trimmed)) {
      return true;
    }
    if (package.category != null && package.category!.trim().isNotEmpty) {
      if (SearchHelper.fuzzyMatch(package.category!, trimmed)) return true;
      if (loc != null) {
        final localizedCategory = loc.translate(package.category!);
        if (localizedCategory != package.category &&
            SearchHelper.fuzzyMatch(localizedCategory, trimmed)) {
          return true;
        }
      }
    }
    return package.courses.any((c) => matchesCourse(c, trimmed, loc: loc));
  }

  static Map<String, CoursePackage> buildParentPackageMap(List<CoursePackage> packages) {
    final map = <String, CoursePackage>{};
    for (final pkg in packages) {
      for (final course in pkg.courses) {
        map.putIfAbsent(course.id, () => pkg);
      }
    }
    return map;
  }
}
