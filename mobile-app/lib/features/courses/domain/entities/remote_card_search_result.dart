import 'package:equatable/equatable.dart';

/// Represents a card match inside a course the user owns (purchased or free),
/// even if the course is not yet downloaded locally.
class OwnedCardMatch extends Equatable {
  final String courseId;
  final String courseTitle;
  final int cardNumber;
  final String questionText;
  final String answerText;

  const OwnedCardMatch({
    required this.courseId,
    required this.courseTitle,
    required this.cardNumber,
    required this.questionText,
    required this.answerText,
  });

  factory OwnedCardMatch.fromJson(Map<String, dynamic> json) {
    return OwnedCardMatch(
      courseId: json['course_id'] as String,
      courseTitle: json['course_title'] as String? ?? '',
      cardNumber: json['card_number'] as int? ?? 0,
      questionText: json['question_text'] as String? ?? '',
      answerText: json['answer_text'] as String? ?? '',
    );
  }

  @override
  List<Object?> get props => [courseId, courseTitle, cardNumber, questionText, answerText];
}

/// Aggregated match count for an unpurchased paid course in the catalog.
/// Protects paid flashcard content by not exposing answers prior to purchase.
class CatalogCourseCardMatchSummary extends Equatable {
  final String courseId;
  final String courseTitle;
  final int matchCount;
  final double price;
  final bool isBundleOnly;

  const CatalogCourseCardMatchSummary({
    required this.courseId,
    required this.courseTitle,
    required this.matchCount,
    required this.price,
    required this.isBundleOnly,
  });

  factory CatalogCourseCardMatchSummary.fromJson(Map<String, dynamic> json) {
    return CatalogCourseCardMatchSummary(
      courseId: json['course_id'] as String,
      courseTitle: json['course_title'] as String? ?? '',
      matchCount: json['match_count'] as int? ?? 0,
      price: (json['price'] as num?)?.toDouble() ?? 0.0,
      isBundleOnly: json['is_bundle_only'] as bool? ?? false,
    );
  }

  @override
  List<Object?> get props => [courseId, courseTitle, matchCount, price, isBundleOnly];
}

class RemoteCardSearchResult extends Equatable {
  final List<OwnedCardMatch> ownedCards;
  final List<CatalogCourseCardMatchSummary> catalogCourseMatches;

  const RemoteCardSearchResult({
    this.ownedCards = const [],
    this.catalogCourseMatches = const [],
  });

  factory RemoteCardSearchResult.fromJson(Map<String, dynamic> json) {
    final ownedList = (json['owned_cards'] as List<dynamic>? ?? [])
        .whereType<Map<String, dynamic>>()
        .map(OwnedCardMatch.fromJson)
        .toList();

    final catalogList = (json['catalog_course_matches'] as List<dynamic>? ?? [])
        .whereType<Map<String, dynamic>>()
        .map(CatalogCourseCardMatchSummary.fromJson)
        .toList();

    return RemoteCardSearchResult(
      ownedCards: ownedList,
      catalogCourseMatches: catalogList,
    );
  }

  @override
  List<Object?> get props => [ownedCards, catalogCourseMatches];
}
