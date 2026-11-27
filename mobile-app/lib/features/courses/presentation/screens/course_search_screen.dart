import 'dart:async';
import 'package:flutter/foundation.dart' show kIsWeb;
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:mobile_app/app/theme.dart';
import 'package:mobile_app/core/event_bus/domain_events.dart';
import 'package:mobile_app/core/event_bus/event_bus.dart';
import 'package:mobile_app/core/localization/app_localizations.dart';
import 'package:mobile_app/core/utils/bidi_utils.dart';
import 'package:mobile_app/core/utils/search_helper.dart';
import 'package:mobile_app/core/widgets/cached_app_image.dart';
import 'package:mobile_app/features/courses/domain/entities/course.dart';
import 'package:mobile_app/features/courses/domain/entities/course_package.dart';
import 'package:mobile_app/features/courses/domain/entities/remote_card_search_result.dart';
import 'package:mobile_app/features/courses/domain/repositories/courses_repository.dart';
import 'package:mobile_app/features/courses/presentation/bloc/courses_bloc.dart';
import 'package:mobile_app/features/courses/presentation/bloc/courses_event.dart';
import 'package:mobile_app/features/courses/presentation/utils/course_search_matcher.dart';
import 'package:mobile_app/features/courses/presentation/widgets/course_purchase_helper.dart';
import 'package:mobile_app/features/courses/presentation/widgets/package_card.dart';
import 'package:mobile_app/features/courses/presentation/widgets/package_details_modal.dart';
import 'package:mobile_app/features/flashcards/domain/entities/flashcard.dart';
import 'package:mobile_app/features/flashcards/domain/repositories/flashcard_repository.dart';
import 'package:mobile_app/features/flashcards/presentation/screens/flashcard_study_screen.dart';
import 'package:mobile_app/injection_container.dart' as di;

class CourseSearchScreen extends StatefulWidget {
  const CourseSearchScreen({super.key});

  @override
  State<CourseSearchScreen> createState() => _CourseSearchScreenState();
}

class _CourseSearchScreenState extends State<CourseSearchScreen> {
  late final CoursesRepository _coursesRepository;
  late final FlashcardRepository _flashcardRepository;
  EventBus? _eventBus;
  StreamSubscription<DomainEvent>? _eventSub;

  int _activeTabIndex = 0; // 0: Courses, 1: Flashcards

  // Full catalog: standalone courses, packages, and bundle-only child courses
  List<Course> _allPlatformCourses = [];
  List<Course> _filteredCourses = [];
  List<CoursePackage> _allPackages = [];
  List<CoursePackage> _filteredPackages = [];
  List<Course> _downloadedCourses = [];
  Map<String, Course> _courseById = {};
  Map<String, CoursePackage> _parentPackageMap = {};
  bool _isOffline = false;

  // Card search state (local downloaded + remote hybrid)
  String? _selectedCourseFilterId; // null = all available courses
  List<Flashcard> _allLoadedCards = [];
  List<Flashcard> _filteredLocalCards = [];
  List<OwnedCardMatch> _remoteOwnedCards = [];
  List<CatalogCourseCardMatchSummary> _remoteCatalogMatches = [];
  bool _isLoadingRemoteCards = false;
  bool _remoteSearchFailed = false;
  Timer? _remoteDebounce;
  int _remoteSearchSeq = 0;

  // In-place download tracking when CoursesBloc is unavailable or for instant feedback
  String? _downloadingCourseId;
  double _downloadProgress = 0.0;

  final TextEditingController _courseSearchController = TextEditingController();
  final TextEditingController _cardSearchController = TextEditingController();

  bool _isLoadingCourses = true;
  bool _isLoadingCards = false;
  String? _errorMessage;

  @override
  void initState() {
    super.initState();
    _coursesRepository = di.sl<CoursesRepository>();
    _flashcardRepository = di.sl<FlashcardRepository>();
    if (di.sl.isRegistered<EventBus>()) {
      _eventBus = di.sl<EventBus>();
      _eventSub = _eventBus!.on<DomainEvent>().listen((event) {
        if (event is CourseDownloaded && mounted) {
          _loadCourses();
        }
      });
    }
    _loadCourses();
  }

  @override
  void dispose() {
    _remoteDebounce?.cancel();
    _eventSub?.cancel();
    _courseSearchController.dispose();
    _cardSearchController.dispose();
    super.dispose();
  }

  CoursesBloc? _tryGetCoursesBloc() {
    try {
      return BlocProvider.of<CoursesBloc>(context, listen: false);
    } catch (_) {
      return null;
    }
  }

  Future<void> _loadCourses() async {
    setState(() {
      _isLoadingCourses = true;
      _errorMessage = null;
    });

    final result = await _coursesRepository.getCoursesAndPackages();
    result.fold(
      (failure) {
        if (!mounted) return;
        setState(() {
          _isLoadingCourses = false;
          _errorMessage = failure.message;
        });
      },
      (data) {
        if (!mounted) return;
        final standaloneCourses = data.$1;
        final packages = data.$2;
        final isOffline = data.$3;

        final parentMap = CourseSearchMatcher.buildParentPackageMap(packages);
        final byId = <String, Course>{};
        for (final c in standaloneCourses) {
          byId[c.id] = c;
        }
        for (final pkg in packages) {
          for (final c in pkg.courses) {
            byId.putIfAbsent(c.id, () => c);
          }
        }

        // In Course Search, expose all standalone/purchased courses plus any
        // bundle-only courses whose parent package is available.
        final searchableCourses = <Course>[...standaloneCourses];
        final standaloneIds = standaloneCourses.map((c) => c.id).toSet();
        for (final pkg in packages) {
          for (final child in pkg.courses) {
            if (!standaloneIds.contains(child.id)) {
              standaloneIds.add(child.id);
              searchableCourses.add(child);
            }
          }
        }

        final downloaded = byId.values
            .where((c) => (c.isPurchased && c.isDownloaded) || (kIsWeb && c.isPurchased))
            .toList();

        setState(() {
          _isOffline = isOffline;
          _allPlatformCourses = searchableCourses;
          _allPackages = packages;
          _parentPackageMap = parentMap;
          _courseById = byId;
          _downloadedCourses = downloaded;
          _isLoadingCourses = false;
        });

        _onCourseSearchChanged(_courseSearchController.text);
        _loadAllDownloadedCards();
      },
    );
  }

  Future<void> _loadAllDownloadedCards() async {
    if (kIsWeb || _downloadedCourses.isEmpty) {
      if (mounted) {
        setState(() {
          _allLoadedCards = [];
          _filteredLocalCards = [];
          _isLoadingCards = false;
        });
      }
      if (_cardSearchController.text.trim().isNotEmpty) {
        _onCardSearchChanged(_cardSearchController.text);
      }
      return;
    }

    if (mounted) {
      setState(() {
        _isLoadingCards = true;
      });
    }

    final List<Flashcard> cards = [];
    for (final course in _downloadedCourses) {
      final courseCards = await _flashcardRepository.getAllCardsForCourse(course.id);
      cards.addAll(courseCards);
    }

    if (mounted) {
      setState(() {
        _allLoadedCards = cards;
        _isLoadingCards = false;
      });
      _onCardSearchChanged(_cardSearchController.text);
    }
  }

  void _onCourseSearchChanged(String query) {
    final loc = mounted ? AppLocalizations.of(context) : null;
    final trimmed = query.trim();
    if (trimmed.isEmpty) {
      setState(() {
        _filteredCourses = _allPlatformCourses
            .where((c) => !c.isBundleOnly || c.isPurchased)
            .toList();
        _filteredPackages = _allPackages;
      });
      return;
    }

    setState(() {
      _filteredCourses = _allPlatformCourses
          .where((course) => CourseSearchMatcher.matchesCourse(course, trimmed, loc: loc))
          .toList();
      _filteredPackages = _allPackages
          .where((pkg) => CourseSearchMatcher.matchesPackage(pkg, trimmed, loc: loc))
          .toList();
    });
  }

  void _onCardSearchChanged(String query) {
    final trimmed = query.trim();
    _remoteDebounce?.cancel();

    if (trimmed.isEmpty) {
      setState(() {
        _filteredLocalCards = [];
        _remoteOwnedCards = [];
        _remoteCatalogMatches = [];
        _isLoadingRemoteCards = false;
        _remoteSearchFailed = false;
      });
      return;
    }

    List<Flashcard> sourceCards = _allLoadedCards;
    if (_selectedCourseFilterId != null) {
      sourceCards = sourceCards.where((c) => c.courseId == _selectedCourseFilterId).toList();
    }

    final localMatches = sourceCards.where((card) {
      final matchesNumber = card.cardNumber.toString() == trimmed;
      final matchesQuestion = SearchHelper.fuzzyMatch(card.questionText, trimmed);
      final matchesAnswer = SearchHelper.fuzzyMatch(card.answerText, trimmed);
      return matchesNumber || matchesQuestion || matchesAnswer;
    }).toList();

    setState(() {
      _filteredLocalCards = localMatches;
    });

    final isNumeric = int.tryParse(trimmed) != null;
    if (!isNumeric && trimmed.length < 2) {
      setState(() {
        _remoteOwnedCards = [];
        _remoteCatalogMatches = [];
        _isLoadingRemoteCards = false;
      });
      return;
    }

    if (_isOffline) {
      setState(() {
        _remoteOwnedCards = [];
        _remoteCatalogMatches = [];
        _isLoadingRemoteCards = false;
        _remoteSearchFailed = true;
      });
      return;
    }

    final int requestSeq = ++_remoteSearchSeq;
    setState(() {
      _isLoadingRemoteCards = true;
      _remoteSearchFailed = false;
    });

    _remoteDebounce = Timer(const Duration(milliseconds: 350), () async {
      final result = await _coursesRepository.searchCardsRemote(
        trimmed,
        courseId: _selectedCourseFilterId,
      );
      if (!mounted || requestSeq != _remoteSearchSeq) return;

      result.fold(
        (_) {
          setState(() {
            _isLoadingRemoteCards = false;
            _remoteSearchFailed = true;
            _remoteOwnedCards = [];
            _remoteCatalogMatches = [];
          });
        },
        (remote) {
          final localKeys = localMatches
              .map((c) => '${c.courseId}_${c.cardNumber}')
              .toSet();
          final dedupedOwned = remote.ownedCards
              .where((m) => !localKeys.contains('${m.courseId}_${m.cardNumber}'))
              .toList();

          setState(() {
            _isLoadingRemoteCards = false;
            _remoteSearchFailed = false;
            _remoteOwnedCards = dedupedOwned;
            _remoteCatalogMatches = remote.catalogCourseMatches;
          });
        },
      );
    });
  }

  void _onCourseFilterChipSelected(String? courseId) {
    setState(() {
      _selectedCourseFilterId = courseId;
    });
    _onCardSearchChanged(_cardSearchController.text);
  }

  void _navigateToCardStudyScreen(Flashcard card) {
    final courseTitle = _courseById[card.courseId]?.title ?? '';
    FlashcardStudyScreen.open(
      context,
      courseId: card.courseId,
      courseTitle: courseTitle,
      initialCardNumber: card.cardNumber,
    ).then((_) {
      _loadAllDownloadedCards();
    });
  }

  Future<void> _downloadCourseInPlace(Course course, {int? openCardNumber}) async {
    if (_downloadingCourseId != null) return;
    final loc = AppLocalizations.of(context);

    setState(() {
      _downloadingCourseId = course.id;
      _downloadProgress = 0.0;
    });

    final result = await _coursesRepository.downloadCourse(
      course.id,
      onProgress: (received, total) {
        if (!mounted) return;
        setState(() {
          _downloadProgress = total > 0 ? (received / total).clamp(0.0, 1.0) : 0.05;
        });
      },
    );

    if (!mounted) return;
    setState(() {
      _downloadingCourseId = null;
      _downloadProgress = 0.0;
    });

    await result.fold(
      (failure) async {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(
            content: Text(failure.message),
            backgroundColor: AppColors.error,
          ),
        );
      },
      (_) async {
        _tryGetCoursesBloc()?.add(LoadCoursesEvent());
        await _loadCourses();
        if (!mounted) return;
        if (openCardNumber != null) {
          await FlashcardStudyScreen.open(
            context,
            courseId: course.id,
            courseTitle: course.title,
            initialCardNumber: openCardNumber,
          );
          if (mounted) {
            _loadAllDownloadedCards();
          }
        } else {
          ScaffoldMessenger.of(context).showSnackBar(
            SnackBar(
              content: Text(loc.readyToStudy),
              backgroundColor: AppColors.courseDownloaded,
            ),
          );
        }
      },
    );
  }

  Future<void> _handlePurchaseCourse(Course course) async {
    final parentPkg = _parentPackageMap[course.id];
    if (course.isBundleOnly && !course.isPurchased && parentPkg != null) {
      PackageDetailsModal.show(
        context,
        package: parentPkg,
        onPurchase: () => _handlePurchasePackage(parentPkg),
      );
      return;
    }

    await CoursePurchaseHelper.purchaseCourse(
      context,
      course,
      onSuccess: () {
        _tryGetCoursesBloc()?.add(LoadCoursesEvent());
        _loadCourses();
      },
    );
  }

  Future<void> _handlePurchasePackage(CoursePackage package) async {
    await CoursePurchaseHelper.purchasePackage(
      context,
      package,
      onSuccess: () {
        _tryGetCoursesBloc()?.add(LoadCoursesEvent());
        _loadCourses();
      },
    );
  }

  void _showCourseDetailsSheet(Course course) {
    final loc = AppLocalizations.of(context);
    final isDownloaded = (course.isPurchased && course.isDownloaded) || (kIsWeb && course.isPurchased);
    final parentPkg = _parentPackageMap[course.id];

    showModalBottomSheet(
      context: context,
      isScrollControlled: true,
      backgroundColor: AppColors.surface,
      shape: const RoundedRectangleBorder(
        borderRadius: BorderRadius.vertical(top: Radius.circular(20)),
      ),
      builder: (ctx) {
        return ConstrainedBox(
          constraints: BoxConstraints(
            maxHeight: MediaQuery.of(ctx).size.height * 0.85,
          ),
          child: SingleChildScrollView(
            padding: EdgeInsets.only(
              left: 20,
              right: 20,
              top: 20,
              bottom: MediaQuery.of(ctx).viewInsets.bottom + 24,
            ),
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                Center(
                  child: Container(
                    width: 40,
                    height: 4,
                    decoration: BoxDecoration(
                      color: AppColors.border,
                      borderRadius: BorderRadius.circular(2),
                    ),
                  ),
                ),
                const SizedBox(height: 16),
                Row(
                  children: [
                    if (course.imageUrl != null && course.imageUrl!.trim().isNotEmpty) ...[
                      ClipRRect(
                        borderRadius: BorderRadius.circular(10),
                        child: CachedAppImage(
                          imageUrl: course.imageUrl,
                          width: 48,
                          height: 48,
                          fit: BoxFit.contain,
                        ),
                      ),
                      const SizedBox(width: 12),
                    ],
                    Expanded(
                      child: Text(
                        course.title,
                        textDirection: detectTextDirection(course.title),
                        style: TextStyle(
                          color: AppColors.textPrimary,
                          fontSize: 18,
                          fontWeight: FontWeight.bold,
                        ),
                      ),
                    ),
                    const SizedBox(width: 8),
                    Container(
                      padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 4),
                      decoration: BoxDecoration(
                        color: isDownloaded
                            ? AppColors.courseDownloaded.withOpacity(0.15)
                            : (course.isPurchased
                                ? AppColors.primary.withOpacity(0.15)
                                : Colors.amber.withOpacity(0.15)),
                        borderRadius: BorderRadius.circular(8),
                        border: Border.all(
                          color: isDownloaded
                              ? AppColors.courseDownloaded
                              : (course.isPurchased ? AppColors.primary : Colors.amber),
                        ),
                      ),
                      child: Text(
                        isDownloaded
                            ? loc.readyToStudy
                            : (course.isPurchased
                                ? loc.downloadNow
                                : CoursePurchaseHelper.formatPrice(course.price, context)),
                        style: TextStyle(
                          color: isDownloaded
                              ? AppColors.courseDownloaded
                              : (course.isPurchased ? AppColors.primary : Colors.amber),
                          fontSize: 12,
                          fontWeight: FontWeight.bold,
                        ),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 12),
                Wrap(
                  spacing: 12,
                  runSpacing: 8,
                  children: [
                    Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Icon(Icons.style_outlined, size: 16, color: AppColors.textSecondary),
                        const SizedBox(width: 4),
                        Text(
                          '${course.cardCount} ${loc.translate('cards_unit')}',
                          style: TextStyle(color: AppColors.textSecondary, fontSize: 13),
                        ),
                      ],
                    ),
                    if (course.category != null && course.category!.isNotEmpty)
                      Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Icon(Icons.category_outlined, size: 16, color: AppColors.textSecondary),
                          const SizedBox(width: 4),
                          Text(
                            loc.translate(course.category!),
                            style: TextStyle(color: AppColors.textSecondary, fontSize: 13),
                          ),
                        ],
                      ),
                    if (parentPkg != null && !course.isPurchased)
                      Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          const Icon(Icons.auto_awesome, size: 15, color: Color(0xFFFF9800)),
                          const SizedBox(width: 4),
                          Text(
                            '${loc.translate('available_in_bundle_prefix')}${parentPkg.title}',
                            style: const TextStyle(
                              color: Color(0xFFFFB300),
                              fontSize: 12.5,
                              fontWeight: FontWeight.w600,
                            ),
                          ),
                        ],
                      ),
                  ],
                ),
                if (course.description != null && course.description!.isNotEmpty) ...[
                  const SizedBox(height: 14),
                  Text(
                    loc.translate('description'),
                    style: TextStyle(color: AppColors.textPrimary, fontSize: 14, fontWeight: FontWeight.bold),
                  ),
                  const SizedBox(height: 6),
                  Text(
                    course.description!,
                    textDirection: detectTextDirection(course.description!),
                    style: TextStyle(color: AppColors.textSecondary, fontSize: 13, height: 1.5),
                  ),
                ],
                const SizedBox(height: 20),
                ElevatedButton.icon(
                  style: ElevatedButton.styleFrom(
                    backgroundColor: (course.isPurchased && !isDownloaded)
                        ? AppColors.primary
                        : (isDownloaded
                            ? AppColors.courseDownloaded
                            : (course.isBundleOnly ? const Color(0xFFFF9800) : AppColors.secondary)),
                    foregroundColor: (!course.isPurchased && !course.isBundleOnly)
                        ? const Color(0xFF181837)
                        : Colors.white,
                    padding: const EdgeInsets.symmetric(vertical: 12),
                    shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
                  ),
                  onPressed: () {
                    Navigator.pop(ctx);
                    if (course.updateAvailable || (course.isPurchased && !isDownloaded)) {
                      _downloadCourseInPlace(course);
                    } else if (isDownloaded) {
                      FlashcardStudyScreen.open(
                        context,
                        courseId: course.id,
                        courseTitle: course.title,
                      );
                    } else {
                      _handlePurchaseCourse(course);
                    }
                  },
                  icon: Icon(
                    course.updateAvailable
                        ? Icons.system_update
                        : (isDownloaded
                            ? Icons.play_arrow
                            : (course.isPurchased
                                ? Icons.download
                                : (course.isBundleOnly ? Icons.auto_awesome : Icons.payment))),
                    size: 18,
                  ),
                  label: Text(
                    course.updateAvailable
                        ? loc.updateNow
                        : (isDownloaded
                            ? loc.startStudy
                            : (course.isPurchased
                                ? loc.downloadNow
                                : (course.isBundleOnly && parentPkg != null
                                    ? loc.translate('view_bundle')
                                    : loc.purchase))),
                    style: const TextStyle(fontWeight: FontWeight.bold, fontSize: 15),
                  ),
                ),
              ],
            ),
          ),
        );
      },
    );
  }

  Widget _buildTabSelector(AppLocalizations loc) {
    return Container(
      margin: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
      padding: const EdgeInsets.all(4),
      decoration: BoxDecoration(
        color: AppColors.surface.withOpacity(0.85),
        borderRadius: BorderRadius.circular(14),
        border: Border.all(color: AppColors.border),
        boxShadow: [
          BoxShadow(
            color: Colors.black.withOpacity(0.08),
            blurRadius: 6,
            offset: const Offset(0, 2),
          ),
        ],
      ),
      child: Row(
        children: [
          Expanded(
            child: GestureDetector(
              onTap: () => setState(() => _activeTabIndex = 0),
              child: AnimatedContainer(
                duration: const Duration(milliseconds: 250),
                curve: Curves.easeInOut,
                padding: const EdgeInsets.symmetric(vertical: 8, horizontal: 8),
                decoration: BoxDecoration(
                  color: _activeTabIndex == 0 ? AppColors.primary : Colors.transparent,
                  borderRadius: BorderRadius.circular(10),
                  boxShadow: _activeTabIndex == 0
                      ? [
                          BoxShadow(
                            color: AppColors.primary.withOpacity(0.3),
                            blurRadius: 6,
                            offset: const Offset(0, 2),
                          ),
                        ]
                      : [],
                ),
                child: Row(
                  mainAxisAlignment: MainAxisAlignment.center,
                  children: [
                    Icon(
                      Icons.school_outlined,
                      size: 18,
                      color: _activeTabIndex == 0 ? Colors.white : AppColors.textSecondary,
                    ),
                    const SizedBox(width: 8),
                    Text(
                      loc.translate('search_courses_tab'),
                      style: TextStyle(
                        color: _activeTabIndex == 0 ? Colors.white : AppColors.textSecondary,
                        fontWeight: FontWeight.bold,
                        fontSize: 13,
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ),
          const SizedBox(width: 4),
          Expanded(
            child: GestureDetector(
              onTap: () => setState(() => _activeTabIndex = 1),
              child: AnimatedContainer(
                duration: const Duration(milliseconds: 250),
                curve: Curves.easeInOut,
                padding: const EdgeInsets.symmetric(vertical: 8, horizontal: 8),
                decoration: BoxDecoration(
                  color: _activeTabIndex == 1 ? AppColors.primary : Colors.transparent,
                  borderRadius: BorderRadius.circular(10),
                  boxShadow: _activeTabIndex == 1
                      ? [
                          BoxShadow(
                            color: AppColors.primary.withOpacity(0.3),
                            blurRadius: 6,
                            offset: const Offset(0, 2),
                          ),
                        ]
                      : [],
                ),
                child: Row(
                  mainAxisAlignment: MainAxisAlignment.center,
                  children: [
                    Icon(
                      Icons.style_outlined,
                      size: 18,
                      color: _activeTabIndex == 1 ? Colors.white : AppColors.textSecondary,
                    ),
                    const SizedBox(width: 8),
                    Text(
                      loc.translate('search_cards_tab'),
                      style: TextStyle(
                        color: _activeTabIndex == 1 ? Colors.white : AppColors.textSecondary,
                        fontWeight: FontWeight.bold,
                        fontSize: 13,
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ),
        ],
      ),
    );
  }

  Widget _buildCoursesSearchTab(AppLocalizations loc) {
    final hasAnyResult = _filteredCourses.isNotEmpty || _filteredPackages.isNotEmpty;

    return Column(
      children: [
        Padding(
          padding: const EdgeInsets.symmetric(horizontal: 16.0, vertical: 4.0),
          child: Container(
            height: 44,
            decoration: BoxDecoration(
              color: AppColors.surface.withOpacity(0.9),
              borderRadius: BorderRadius.circular(12),
              border: Border.all(color: AppColors.border),
            ),
            child: TextField(
              controller: _courseSearchController,
              onChanged: _onCourseSearchChanged,
              style: TextStyle(color: AppColors.textPrimary, fontSize: 13),
              decoration: InputDecoration(
                hintText: loc.translate('search_courses_catalog_hint'),
                hintStyle: TextStyle(color: AppColors.textSecondary.withOpacity(0.7), fontSize: 13),
                prefixIcon: Icon(Icons.search, size: 20, color: AppColors.primary),
                suffixIcon: _courseSearchController.text.isNotEmpty
                    ? IconButton(
                        icon: Icon(Icons.clear, size: 18, color: AppColors.textSecondary),
                        onPressed: () {
                          _courseSearchController.clear();
                          _onCourseSearchChanged('');
                        },
                      )
                    : null,
                contentPadding: const EdgeInsets.symmetric(vertical: 10, horizontal: 12),
                border: InputBorder.none,
              ),
            ),
          ),
        ),
        const SizedBox(height: 6),
        Expanded(
          child: !hasAnyResult
              ? Center(
                  child: Text(
                    loc.translate('no_courses_found_for_query'),
                    style: TextStyle(color: AppColors.textSecondary),
                  ),
                )
              : ListView(
                  padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
                  children: [
                    if (_filteredPackages.isNotEmpty) ...[
                      Padding(
                        padding: const EdgeInsets.only(bottom: 6),
                        child: Text(
                          loc.translate('course_bundles'),
                          style: TextStyle(
                            color: AppColors.textSecondary,
                            fontSize: 12,
                            fontWeight: FontWeight.bold,
                          ),
                        ),
                      ),
                      ..._filteredPackages.map(
                        (pkg) => PackageCard(
                          package: pkg,
                          onTap: () => PackageDetailsModal.show(
                            context,
                            package: pkg,
                            onPurchase: () => _handlePurchasePackage(pkg),
                          ),
                          onPurchase: () => _handlePurchasePackage(pkg),
                        ),
                      ),
                      if (_filteredCourses.isNotEmpty) const SizedBox(height: 8),
                    ],
                    ..._filteredCourses.map((course) => _buildSearchCourseCard(course, loc)),
                  ],
                ),
        ),
      ],
    );
  }

  Widget _buildSearchCourseCard(Course course, AppLocalizations loc) {
    final isDownloaded = (course.isPurchased && course.isDownloaded) || (kIsWeb && course.isPurchased);
    final isDownloading = _downloadingCourseId == course.id;
    final parentPkg = _parentPackageMap[course.id];

    return Card(
      margin: const EdgeInsets.only(bottom: 10),
      color: AppColors.surface.withOpacity(0.8),
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(12),
        side: BorderSide(color: AppColors.border.withOpacity(0.6)),
      ),
      child: ListTile(
        contentPadding: const EdgeInsets.symmetric(horizontal: 14, vertical: 6),
        leading: ClipRRect(
          borderRadius: BorderRadius.circular(10),
          child: Container(
            width: 44,
            height: 44,
            color: isDownloaded
                ? AppColors.courseDownloaded.withOpacity(0.15)
                : AppColors.primary.withOpacity(0.12),
            child: (course.imageUrl != null && course.imageUrl!.trim().isNotEmpty)
                ? CachedAppImage(
                    imageUrl: course.imageUrl,
                    fit: BoxFit.contain,
                    placeholder: Icon(
                      isDownloaded ? Icons.folder_special : Icons.menu_book_rounded,
                      color: isDownloaded ? AppColors.courseDownloaded : AppColors.primary,
                      size: 22,
                    ),
                    errorWidget: Icon(
                      isDownloaded ? Icons.folder_special : Icons.menu_book_rounded,
                      color: isDownloaded ? AppColors.courseDownloaded : AppColors.primary,
                      size: 22,
                    ),
                  )
                : Icon(
                    isDownloaded ? Icons.folder_special : Icons.menu_book_rounded,
                    color: isDownloaded ? AppColors.courseDownloaded : AppColors.primary,
                    size: 22,
                  ),
          ),
        ),
        title: Text(
          course.title,
          textDirection: detectTextDirection(course.title),
          maxLines: 1,
          overflow: TextOverflow.ellipsis,
          style: TextStyle(
            color: AppColors.textPrimary,
            fontWeight: FontWeight.bold,
            fontSize: 14,
          ),
        ),
        subtitle: Padding(
          padding: const EdgeInsets.only(top: 4.0),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(
                children: [
                  Text(
                    '${course.cardCount} ${loc.translate('cards_unit')}',
                    style: TextStyle(color: AppColors.textSecondary, fontSize: 12),
                  ),
                  if (course.category != null && course.category!.isNotEmpty) ...[
                    const SizedBox(width: 8),
                    Text('•', style: TextStyle(color: AppColors.textSecondary, fontSize: 12)),
                    const SizedBox(width: 8),
                    Flexible(
                      child: Text(
                        loc.translate(course.category!),
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(color: AppColors.textSecondary, fontSize: 12),
                      ),
                    ),
                  ],
                ],
              ),
              if (parentPkg != null && !course.isPurchased) ...[
                const SizedBox(height: 3),
                Text(
                  '${loc.translate('available_in_bundle_prefix')}${parentPkg.title}',
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: const TextStyle(
                    color: Color(0xFFFFB300),
                    fontSize: 11,
                    fontWeight: FontWeight.w600,
                  ),
                ),
              ],
            ],
          ),
        ),
        trailing: isDownloading
            ? SizedBox(
                width: 24,
                height: 24,
                child: CircularProgressIndicator(
                  value: _downloadProgress > 0 ? _downloadProgress : null,
                  strokeWidth: 2.2,
                  color: AppColors.primary,
                ),
              )
            : Container(
                padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                decoration: BoxDecoration(
                  color: isDownloaded
                      ? AppColors.courseDownloaded.withOpacity(0.15)
                      : (course.isPurchased
                          ? AppColors.primary.withOpacity(0.15)
                          : (course.price == 0
                              ? AppColors.courseDownloaded.withOpacity(0.15)
                              : Colors.amber.withOpacity(0.15))),
                  borderRadius: BorderRadius.circular(6),
                  border: Border.all(
                    color: isDownloaded
                        ? AppColors.courseDownloaded.withOpacity(0.5)
                        : (course.isPurchased
                            ? AppColors.primary.withOpacity(0.5)
                            : (course.price == 0
                                ? AppColors.courseDownloaded.withOpacity(0.5)
                                : Colors.amber.withOpacity(0.5))),
                  ),
                ),
                child: Text(
                  isDownloaded
                      ? loc.readyToStudy
                      : (course.isPurchased
                          ? loc.downloadNow
                          : CoursePurchaseHelper.formatPrice(course.price, context)),
                  style: TextStyle(
                    color: isDownloaded
                        ? AppColors.courseDownloaded
                        : (course.isPurchased
                            ? AppColors.primary
                            : (course.price == 0 ? AppColors.courseDownloaded : Colors.amber)),
                    fontSize: 11,
                    fontWeight: FontWeight.bold,
                  ),
                ),
              ),
        onTap: () {
          if (isDownloaded && !course.updateAvailable) {
            FlashcardStudyScreen.open(
              context,
              courseId: course.id,
              courseTitle: course.title,
            );
          } else {
            _showCourseDetailsSheet(course);
          }
        },
      ),
    );
  }

  Widget _buildCardsSearchTab(AppLocalizations loc) {
    final isFa = Localizations.localeOf(context).languageCode == 'fa';
    final query = _cardSearchController.text.trim();
    final filterableCourses = _allPlatformCourses
        .where((c) => !c.isBundleOnly || c.isPurchased)
        .toList();

    final hasAnyCardResults = _filteredLocalCards.isNotEmpty ||
        _remoteOwnedCards.isNotEmpty ||
        _remoteCatalogMatches.isNotEmpty;

    return Column(
      children: [
        // Filter Chips Row (All Courses + Individual Courses across downloaded & catalog)
        if (filterableCourses.isNotEmpty)
          Container(
            height: 36,
            margin: const EdgeInsets.only(top: 2, bottom: 6),
            child: ListView.separated(
              scrollDirection: Axis.horizontal,
              padding: const EdgeInsets.symmetric(horizontal: 16),
              itemCount: filterableCourses.length + 1,
              separatorBuilder: (_, __) => const SizedBox(width: 6),
              itemBuilder: (context, idx) {
                if (idx == 0) {
                  final isSelected = _selectedCourseFilterId == null;
                  return ChoiceChip(
                    showCheckmark: false,
                    visualDensity: VisualDensity.compact,
                    padding: const EdgeInsets.symmetric(horizontal: 6),
                    avatar: Icon(
                      Icons.layers_outlined,
                      size: 13,
                      color: isSelected ? Colors.white : AppColors.textSecondary,
                    ),
                    label: Text(
                      loc.translate('all_courses_filter'),
                      style: TextStyle(
                        color: isSelected ? Colors.white : AppColors.textSecondary,
                        fontSize: 11.5,
                        fontWeight: isSelected ? FontWeight.bold : FontWeight.normal,
                      ),
                    ),
                    selected: isSelected,
                    selectedColor: AppColors.primary,
                    backgroundColor: AppColors.surface.withOpacity(0.7),
                    shape: RoundedRectangleBorder(
                      borderRadius: BorderRadius.circular(8),
                      side: BorderSide(color: isSelected ? AppColors.primary : AppColors.border),
                    ),
                    onSelected: (_) => _onCourseFilterChipSelected(null),
                  );
                }

                final course = filterableCourses[idx - 1];
                final isSelected = _selectedCourseFilterId == course.id;
                final isDownloaded = (course.isPurchased && course.isDownloaded) || (kIsWeb && course.isPurchased);
                return ChoiceChip(
                  showCheckmark: false,
                  visualDensity: VisualDensity.compact,
                  padding: const EdgeInsets.symmetric(horizontal: 6),
                  avatar: Icon(
                    isDownloaded ? Icons.offline_pin : Icons.cloud_outlined,
                    size: 13,
                    color: isSelected ? Colors.white : AppColors.textSecondary,
                  ),
                  label: Text(
                    course.title,
                    textDirection: detectTextDirection(course.title),
                    style: TextStyle(
                      color: isSelected ? Colors.white : AppColors.textSecondary,
                      fontSize: 11.5,
                      fontWeight: isSelected ? FontWeight.bold : FontWeight.normal,
                    ),
                  ),
                  selected: isSelected,
                  selectedColor: AppColors.primary,
                  backgroundColor: AppColors.surface.withOpacity(0.7),
                  shape: RoundedRectangleBorder(
                    borderRadius: BorderRadius.circular(8),
                    side: BorderSide(color: isSelected ? AppColors.primary : AppColors.border),
                  ),
                  onSelected: (_) => _onCourseFilterChipSelected(course.id),
                );
              },
            ),
          ),

        // Search Input
        Padding(
          padding: const EdgeInsets.symmetric(horizontal: 16.0, vertical: 4.0),
          child: Container(
            height: 44,
            decoration: BoxDecoration(
              color: AppColors.surface.withOpacity(0.9),
              borderRadius: BorderRadius.circular(12),
              border: Border.all(color: AppColors.border),
            ),
            child: TextField(
              controller: _cardSearchController,
              onChanged: _onCardSearchChanged,
              style: TextStyle(color: AppColors.textPrimary, fontSize: 13),
              decoration: InputDecoration(
                hintText: loc.translate('search_cards_hint'),
                hintStyle: TextStyle(color: AppColors.textSecondary.withOpacity(0.7), fontSize: 13),
                prefixIcon: Icon(Icons.search, size: 20, color: AppColors.primary),
                suffixIcon: _cardSearchController.text.isNotEmpty
                    ? IconButton(
                        icon: Icon(Icons.clear, size: 18, color: AppColors.textSecondary),
                        onPressed: () {
                          _cardSearchController.clear();
                          _onCardSearchChanged('');
                        },
                      )
                    : null,
                contentPadding: const EdgeInsets.symmetric(vertical: 10, horizontal: 12),
                border: InputBorder.none,
              ),
            ),
          ),
        ),

        if (_remoteSearchFailed && query.isNotEmpty)
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 4),
            child: Container(
              padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 6),
              decoration: BoxDecoration(
                color: Colors.orange.withOpacity(0.12),
                borderRadius: BorderRadius.circular(8),
                border: Border.all(color: Colors.orange.withOpacity(0.35)),
              ),
              child: Row(
                children: [
                  const Icon(Icons.wifi_off, size: 15, color: Colors.orange),
                  const SizedBox(width: 8),
                  Expanded(
                    child: Text(
                      loc.translate('cards_search_offline_notice'),
                      style: const TextStyle(color: Colors.orange, fontSize: 11.5),
                    ),
                  ),
                ],
              ),
            ),
          ),

        const SizedBox(height: 6),

        // Card Results List
        Expanded(
          child: _isLoadingCards && query.isEmpty
              ? Center(child: CircularProgressIndicator(color: AppColors.primary))
              : query.isEmpty
                  ? Center(
                      child: Padding(
                        padding: const EdgeInsets.symmetric(horizontal: 24),
                        child: Column(
                          mainAxisAlignment: MainAxisAlignment.center,
                          children: [
                            Icon(Icons.search, size: 48, color: AppColors.textSecondary.withOpacity(0.4)),
                            const SizedBox(height: 12),
                            Text(
                              loc.translate('type_to_search'),
                              textAlign: TextAlign.center,
                              style: TextStyle(color: AppColors.textSecondary, fontSize: 13),
                            ),
                          ],
                        ),
                      ),
                    )
                  : (!hasAnyCardResults && !_isLoadingRemoteCards)
                      ? Center(
                          child: Text(
                            loc.translate('no_matching_cards'),
                            style: TextStyle(color: AppColors.textSecondary),
                          ),
                        )
                      : ListView(
                          padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
                          children: [
                            if (_isLoadingRemoteCards)
                              Padding(
                                padding: const EdgeInsets.only(bottom: 10),
                                child: LinearProgressIndicator(
                                  minHeight: 2,
                                  color: AppColors.primary,
                                  backgroundColor: AppColors.primary.withOpacity(0.15),
                                ),
                              ),
                            ..._filteredLocalCards.map((card) => _buildLocalCardTile(card, loc, isFa)),
                            ..._remoteOwnedCards.map((match) => _buildRemoteOwnedCardTile(match, loc, isFa)),
                            if (_remoteCatalogMatches.isNotEmpty) ...[
                              Padding(
                                padding: const EdgeInsets.only(top: 6, bottom: 8),
                                child: Text(
                                  loc.translate('more_results_in_catalog'),
                                  style: TextStyle(
                                    color: AppColors.primary,
                                    fontSize: 12.5,
                                    fontWeight: FontWeight.bold,
                                  ),
                                ),
                              ),
                              ..._remoteCatalogMatches.map((summary) => _buildCatalogMatchSummaryTile(summary, loc)),
                            ],
                          ],
                        ),
        ),
      ],
    );
  }

  Widget _buildLocalCardTile(Flashcard card, AppLocalizations loc, bool isFa) {
    final course = _courseById[card.courseId];

    Color statusColor = AppColors.box1;
    if (card.progress.currentBox == 2) statusColor = AppColors.box2;
    if (card.progress.currentBox == 3) statusColor = AppColors.box3;
    if (card.progress.currentBox == 4) statusColor = AppColors.box4;
    if (card.progress.currentBox == 5) statusColor = AppColors.box5;
    if (card.progress.currentBox >= 6) statusColor = AppColors.finished;

    return Card(
      margin: const EdgeInsets.only(bottom: 10),
      color: AppColors.surface.withOpacity(0.7),
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(12),
        side: BorderSide(color: AppColors.border.withOpacity(0.6)),
      ),
      child: ListTile(
        contentPadding: const EdgeInsets.symmetric(horizontal: 14, vertical: 8),
        title: Row(
          children: [
            Text(
              isFa ? 'کارت شماره ${card.cardNumber}' : 'Card #${card.cardNumber}',
              style: TextStyle(
                color: AppColors.textPrimary,
                fontWeight: FontWeight.bold,
                fontSize: 13.5,
              ),
            ),
            const SizedBox(width: 8),
            Container(
              padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
              decoration: BoxDecoration(
                color: statusColor.withOpacity(0.15),
                borderRadius: BorderRadius.circular(4),
                border: Border.all(color: statusColor.withOpacity(0.4)),
              ),
              child: Text(
                card.progress.currentBox >= 6
                    ? loc.translate('finished_box')
                    : '${loc.translate('box_label_prefix')}${card.progress.currentBox}',
                style: TextStyle(color: statusColor, fontSize: 10, fontWeight: FontWeight.bold),
              ),
            ),
          ],
        ),
        subtitle: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const SizedBox(height: 6),
            Text(
              card.questionText,
              textDirection: detectTextDirection(card.questionText),
              maxLines: 2,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(color: AppColors.textSecondary, fontSize: 12.5, height: 1.4),
            ),
            if (course != null) ...[
              const SizedBox(height: 4),
              Text(
                '${loc.translate('course_label_prefix')}${course.title}',
                textDirection: detectTextDirection(course.title),
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(color: AppColors.primary, fontSize: 11, fontWeight: FontWeight.w600),
              ),
            ],
          ],
        ),
        trailing: Icon(
          Directionality.of(context) == TextDirection.rtl
              ? Icons.arrow_back_ios
              : Icons.arrow_forward_ios,
          size: 15,
          color: AppColors.primary,
        ),
        onTap: () => _navigateToCardStudyScreen(card),
      ),
    );
  }

  Widget _buildRemoteOwnedCardTile(OwnedCardMatch match, AppLocalizations loc, bool isFa) {
    final course = _courseById[match.courseId];
    final isDownloading = _downloadingCourseId == match.courseId;

    return Card(
      margin: const EdgeInsets.only(bottom: 10),
      color: AppColors.surface.withOpacity(0.7),
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(12),
        side: BorderSide(color: AppColors.primary.withOpacity(0.35)),
      ),
      child: ListTile(
        contentPadding: const EdgeInsets.symmetric(horizontal: 14, vertical: 8),
        title: Row(
          children: [
            Text(
              isFa ? 'کارت شماره ${match.cardNumber}' : 'Card #${match.cardNumber}',
              style: TextStyle(
                color: AppColors.textPrimary,
                fontWeight: FontWeight.bold,
                fontSize: 13.5,
              ),
            ),
            const SizedBox(width: 8),
            Container(
              padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
              decoration: BoxDecoration(
                color: AppColors.primary.withOpacity(0.15),
                borderRadius: BorderRadius.circular(4),
                border: Border.all(color: AppColors.primary.withOpacity(0.4)),
              ),
              child: Text(
                loc.translate('download_to_study_card'),
                style: TextStyle(color: AppColors.primary, fontSize: 10, fontWeight: FontWeight.bold),
              ),
            ),
          ],
        ),
        subtitle: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const SizedBox(height: 6),
            Text(
              match.questionText,
              textDirection: detectTextDirection(match.questionText),
              maxLines: 2,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(color: AppColors.textSecondary, fontSize: 12.5, height: 1.4),
            ),
            const SizedBox(height: 4),
            Text(
              '${loc.translate('course_label_prefix')}${match.courseTitle}',
              textDirection: detectTextDirection(match.courseTitle),
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(color: AppColors.primary, fontSize: 11, fontWeight: FontWeight.w600),
            ),
          ],
        ),
        trailing: isDownloading
            ? SizedBox(
                width: 20,
                height: 20,
                child: CircularProgressIndicator(
                  value: _downloadProgress > 0 ? _downloadProgress : null,
                  strokeWidth: 2,
                  color: AppColors.primary,
                ),
              )
            : Icon(Icons.download_for_offline_outlined, size: 20, color: AppColors.primary),
        onTap: () {
          if (course != null) {
            _downloadCourseInPlace(course, openCardNumber: match.cardNumber);
          }
        },
      ),
    );
  }

  Widget _buildCatalogMatchSummaryTile(CatalogCourseCardMatchSummary summary, AppLocalizations loc) {
    final course = _courseById[summary.courseId];
    final parentPkg = _parentPackageMap[summary.courseId];

    return Card(
      margin: const EdgeInsets.only(bottom: 10),
      color: AppColors.surface.withOpacity(0.7),
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(12),
        side: BorderSide(color: Colors.amber.withOpacity(0.4)),
      ),
      child: ListTile(
        contentPadding: const EdgeInsets.symmetric(horizontal: 14, vertical: 6),
        leading: Container(
          width: 40,
          height: 40,
          decoration: BoxDecoration(
            color: Colors.amber.withOpacity(0.15),
            borderRadius: BorderRadius.circular(10),
          ),
          child: const Icon(Icons.lock_outline, color: Colors.amber, size: 20),
        ),
        title: Text(
          summary.courseTitle,
          textDirection: detectTextDirection(summary.courseTitle),
          maxLines: 1,
          overflow: TextOverflow.ellipsis,
          style: TextStyle(
            color: AppColors.textPrimary,
            fontWeight: FontWeight.bold,
            fontSize: 13.5,
          ),
        ),
        subtitle: Padding(
          padding: const EdgeInsets.only(top: 4),
          child: Text(
            '${loc.translate('cards_matched_in_course').replaceAll('{count}', '${summary.matchCount}')} • ${loc.translate('purchase_to_unlock_cards')}',
            style: TextStyle(color: AppColors.textSecondary, fontSize: 11.5),
          ),
        ),
        trailing: Container(
          padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
          decoration: BoxDecoration(
            color: Colors.amber.withOpacity(0.15),
            borderRadius: BorderRadius.circular(6),
            border: Border.all(color: Colors.amber.withOpacity(0.5)),
          ),
          child: Text(
            summary.isBundleOnly && parentPkg != null
                ? loc.translate('view_bundle')
                : CoursePurchaseHelper.formatPrice(summary.price, context),
            style: const TextStyle(color: Colors.amber, fontSize: 11, fontWeight: FontWeight.bold),
          ),
        ),
        onTap: () {
          if (course != null) {
            _showCourseDetailsSheet(course);
          } else if (parentPkg != null) {
            PackageDetailsModal.show(
              context,
              package: parentPkg,
              onPurchase: () => _handlePurchasePackage(parentPkg),
            );
          }
        },
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final loc = AppLocalizations.of(context);

    return Scaffold(
      backgroundColor: AppColors.background,
      appBar: AppBar(
        backgroundColor: Colors.transparent,
        elevation: 0,
        leading: IconButton(
          icon: Icon(Icons.arrow_back, color: AppColors.textPrimary),
          onPressed: () => Navigator.pop(context),
        ),
        title: Text(
          loc.translate('typo_search_title'),
          style: TextStyle(color: AppColors.textPrimary, fontWeight: FontWeight.bold),
        ),
      ),
      body: _isLoadingCourses
          ? Center(child: CircularProgressIndicator(color: AppColors.primary))
          : _errorMessage != null
              ? Center(
                  child: Padding(
                    padding: const EdgeInsets.all(24.0),
                    child: Text(_errorMessage!, style: TextStyle(color: AppColors.error)),
                  ),
                )
              : Column(
                  children: [
                    _buildTabSelector(loc),
                    Expanded(
                      child: _activeTabIndex == 0
                          ? _buildCoursesSearchTab(loc)
                          : _buildCardsSearchTab(loc),
                    ),
                  ],
                ),
    );
  }
}
