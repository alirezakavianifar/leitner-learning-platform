import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_app/core/database/database_helper.dart';
import 'package:mobile_app/core/error/failures.dart';
import 'package:mobile_app/core/localization/app_localizations.dart';
import 'package:mobile_app/core/services/deep_link_service.dart';
import 'package:mobile_app/core/services/payment_provider.dart';
import 'package:mobile_app/core/services/storage_service.dart';
import 'package:mobile_app/core/usecase/usecase.dart';
import 'package:mobile_app/features/courses/data/datasources/courses_local_data_source.dart';
import 'package:mobile_app/features/courses/data/models/course_model.dart';
import 'package:mobile_app/features/courses/data/models/course_package_model.dart';
import 'package:mobile_app/features/courses/domain/entities/course.dart';
import 'package:mobile_app/features/courses/domain/entities/course_package.dart';
import 'package:mobile_app/features/courses/domain/entities/remote_card_search_result.dart';
import 'package:mobile_app/features/courses/domain/repositories/courses_repository.dart';
import 'package:mobile_app/features/courses/domain/usecases/download_course.dart';
import 'package:mobile_app/features/courses/domain/usecases/get_courses_and_packages.dart';
import 'package:mobile_app/features/courses/presentation/bloc/courses_bloc.dart';
import 'package:mobile_app/features/courses/presentation/screens/course_search_screen.dart';
import 'package:mobile_app/features/courses/presentation/screens/courses_screen.dart';
import 'package:mobile_app/features/flashcards/domain/entities/card_progress.dart';
import 'package:mobile_app/features/flashcards/domain/entities/flashcard.dart';
import 'package:mobile_app/features/flashcards/domain/repositories/flashcard_repository.dart';
import 'package:mobile_app/injection_container.dart' as di;
import 'package:sqflite_common_ffi/sqflite_ffi.dart';

class _FakeStorageService extends Fake implements StorageService {
  final Map<String, String> _values = {};

  @override
  Future<String?> readSecure(String key) async => _values[key];

  @override
  Future<void> writeSecure(String key, String value) async => _values[key] = value;

  @override
  Future<void> deleteSecure(String key) async => _values.remove(key);
}

class _FakeCoursesRepository extends Fake implements CoursesRepository {
  List<Course> courses = [];
  List<CoursePackage> packages = [];
  bool isOffline = false;
  RemoteCardSearchResult remoteCardResult = const RemoteCardSearchResult();
  final List<String> downloadedCourseCalls = [];

  @override
  Future<Either<Failure, (List<Course>, bool)>> getCourses() async {
    return Right((courses, isOffline));
  }

  @override
  Future<Either<Failure, (List<Course>, List<CoursePackage>, bool)>> getCoursesAndPackages() async {
    return Right((courses, packages, isOffline));
  }

  @override
  Future<Either<Failure, RemoteCardSearchResult>> searchCardsRemote(
    String query, {
    String? courseId,
    int limit = 50,
  }) async {
    return Right(remoteCardResult);
  }

  @override
  Future<Either<Failure, void>> downloadCourse(
    String courseId, {
    void Function(int received, int total)? onProgress,
    void Function(String stage)? onStage,
  }) async {
    downloadedCourseCalls.add(courseId);
    onStage?.call('completed');
    onProgress?.call(100, 100);
    return const Right(null);
  }
}

class _FakeFlashcardRepository extends Fake implements FlashcardRepository {
  Map<String, List<Flashcard>> cardsByCourse = {};

  @override
  Future<List<Flashcard>> getAllCardsForCourse(String courseId) async {
    return cardsByCourse[courseId] ?? [];
  }
}

class _FakePaymentProvider extends Fake implements PaymentProvider {
  @override
  String get providerName => 'FAKE';

  @override
  Future<int> restorePurchases() async => 0;

  @override
  Future<bool> purchaseCourse(String courseId, {String? sku}) async => true;

  @override
  Future<bool> purchasePackage(String packageId, {String? sku}) async => true;
}

class _FakeDeepLinkService extends Fake implements DeepLinkService {
  final _controller = StreamController<PaymentResult>.broadcast();

  @override
  Stream<PaymentResult> get paymentResults => _controller.stream;
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  sqfliteFfiInit();
  databaseFactory = databaseFactoryFfi;

  group('CoursesLocalDataSource Bundle-Only Course Caching', () {
    late Directory tempDir;
    late DatabaseHelper dbHelper;
    late CoursesLocalDataSourceImpl localDataSource;

    setUp(() async {
      tempDir = Directory.systemTemp.createTempSync('search_cache_test_');
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger.setMockMethodCallHandler(
        const MethodChannel('plugins.flutter.io/path_provider'),
        (MethodCall call) async => tempDir.path,
      );
      dbHelper = DatabaseHelper(_FakeStorageService());
      localDataSource = CoursesLocalDataSourceImpl(databaseHelper: dbHelper);
    });

    tearDown(() async {
      await dbHelper.closeAll();
      if (tempDir.existsSync()) {
        tempDir.deleteSync(recursive: true);
      }
    });

    test('getCachedPackages retains unpurchased isBundleOnly child courses while getCachedCourses hides them', () async {
      const standalone = CourseModel(
        id: 'c-standalone',
        title: 'Standalone Vocabulary',
        price: 10000,
        cardCount: 100,
        isPurchased: false,
        version: 1,
        isBundleOnly: false,
      );

      const bundleOnlyChild = CourseModel(
        id: 'c-bundle-only',
        title: 'Bundle Exclusive Writing',
        description: 'Only inside IELTS bundle',
        price: 40000,
        cardCount: 80,
        isPurchased: false,
        version: 1,
        isBundleOnly: true,
      );

      const pkg = CoursePackageModel(
        id: 'pkg-ielts',
        title: 'IELTS Bundle',
        price: 50000,
        totalCardCount: 180,
        isPurchased: false,
        coursesCount: 2,
        courses: [standalone, bundleOnlyChild],
      );

      await localDataSource.cacheCourses(
        const [standalone],
        packageCourses: const [standalone, bundleOnlyChild],
      );
      await localDataSource.cachePackages(const [pkg]);

      final publicCached = await localDataSource.getCachedCourses();
      expect(publicCached.map((c) => c.id), ['c-standalone']);

      final allCached = await localDataSource.getCachedCourses(includeBundleOnly: true);
      final cachedPackages = await localDataSource.getCachedPackages(allCached);
      expect(cachedPackages.length, 1);
      expect(cachedPackages.first.courses.length, 2);
      expect(cachedPackages.first.courses.any((c) => c.id == 'c-bundle-only'), isTrue);
    });
  });

  group('CourseSearchScreen & CoursesScreen Full Catalog Search Widget Tests', () {
    late _FakeCoursesRepository fakeCoursesRepo;
    late _FakeFlashcardRepository fakeFlashcardRepo;

    const downloadedCourse = Course(
      id: 'c-downloaded',
      title: 'Downloaded Grammar',
      description: 'Offline grammar lessons',
      category: 'Foreign Languages',
      price: 0,
      cardCount: 50,
      version: 1,
      isPurchased: true,
      isDownloaded: true,
    );

    const purchasedNotDownloaded = Course(
      id: 'c-owned-cloud',
      title: 'Owned Cloud Phrasal Verbs',
      description: 'Purchased but not yet downloaded',
      category: 'Foreign Languages',
      price: 30000,
      cardCount: 120,
      version: 1,
      isPurchased: true,
      isDownloaded: false,
    );

    const unpurchasedCatalogCourse = Course(
      id: 'c-catalog',
      title: 'TOEFL Speaking Pro',
      description: 'Academic speaking mastery',
      category: 'Exams & Academics',
      price: 90000,
      cardCount: 300,
      version: 1,
      isPurchased: false,
      isDownloaded: false,
    );

    const bundleOnlyCourse = Course(
      id: 'c-bundle-only',
      title: 'IELTS Writing Task 2',
      description: 'Exclusive essay formulas',
      category: 'Exams & Academics',
      price: 70000,
      cardCount: 150,
      version: 1,
      isPurchased: false,
      isDownloaded: false,
      isBundleOnly: true,
    );

    const bundlePkg = CoursePackage(
      id: 'pkg-1',
      title: 'Ultimate IELTS Pack',
      description: 'Includes writing and speaking',
      category: 'Exams & Academics',
      price: 140000,
      totalCardCount: 450,
      coursesCount: 2,
      isPurchased: false,
      courses: [unpurchasedCatalogCourse, bundleOnlyCourse],
    );

    setUp(() async {
      await di.sl.reset();
      fakeCoursesRepo = _FakeCoursesRepository()
        ..courses = [downloadedCourse, purchasedNotDownloaded, unpurchasedCatalogCourse]
        ..packages = [bundlePkg];

      fakeFlashcardRepo = _FakeFlashcardRepository()
        ..cardsByCourse = {
          'c-downloaded': const [
            Flashcard(
              id: 'card-local-1',
              courseId: 'c-downloaded',
              cardNumber: 7,
              questionText: 'Present simple usage',
              answerText: 'Habits and facts',
              progress: CardProgress(
                id: 'c-downloaded_7',
                courseId: 'c-downloaded',
                cardNumber: 7,
                currentBox: 1,
                isSynced: true,
                hasEnteredLeitner: true,
              ),
            ),
          ],
        };

      di.sl.registerSingleton<CoursesRepository>(fakeCoursesRepo);
      di.sl.registerSingleton<FlashcardRepository>(fakeFlashcardRepo);
      di.sl.registerSingleton<di.AppConfig>(di.AppConfig(flavor: 'premium'));
      di.sl.registerSingleton<PaymentProvider>(_FakePaymentProvider());
      di.sl.registerSingleton<DeepLinkService>(_FakeDeepLinkService());
    });

    tearDown(() async {
      await di.sl.reset();
    });

    Widget wrapWithApp(Widget child) {
      return MaterialApp(
        locale: const Locale('en'),
        supportedLocales: const [Locale('en'), Locale('fa')],
        localizationsDelegates: const [
          AppLocalizations.delegate,
          GlobalMaterialLocalizations.delegate,
          GlobalWidgetsLocalizations.delegate,
          GlobalCupertinoLocalizations.delegate,
        ],
        home: child,
      );
    }

    testWidgets('CourseSearchScreen finds non-downloaded courses, packages, bundle-only courses, and triggers download', (tester) async {
      await tester.pumpWidget(wrapWithApp(const CourseSearchScreen()));
      await tester.pumpAndSettle();

      // Initially displays catalog courses and packages (not only downloaded ones)
      expect(find.text('Downloaded Grammar'), findsOneWidget);
      expect(find.text('Owned Cloud Phrasal Verbs'), findsOneWidget);
      expect(find.text('TOEFL Speaking Pro'), findsOneWidget);
      expect(find.text('Ultimate IELTS Pack'), findsOneWidget);

      // Search for a bundle-only course that isn't downloaded or standalone
      await tester.enterText(find.byType(TextField).first, 'Writing Task');
      await tester.pumpAndSettle();
      expect(find.text('IELTS Writing Task 2'), findsOneWidget);
      expect(find.text('Ultimate IELTS Pack'), findsOneWidget);

      // Search for purchased-but-not-downloaded course and tap to download directly
      await tester.enterText(find.byType(TextField).first, 'Phrasal');
      await tester.pumpAndSettle();
      expect(find.text('Owned Cloud Phrasal Verbs'), findsOneWidget);

      await tester.tap(find.text('Owned Cloud Phrasal Verbs'));
      await tester.pumpAndSettle();

      // Modal shows Download Now action button rather than exiting search
      expect(find.text('Download Now'), findsWidgets);
      await tester.tap(find.widgetWithText(ElevatedButton, 'Download Now'));
      await tester.pumpAndSettle();

      expect(fakeCoursesRepo.downloadedCourseCalls, ['c-owned-cloud']);
    });

    testWidgets('CourseSearchScreen Search Cards tab combines local downloaded cards and remote non-downloaded matches', (tester) async {
      fakeCoursesRepo.remoteCardResult = const RemoteCardSearchResult(
        ownedCards: [
          OwnedCardMatch(
            courseId: 'c-owned-cloud',
            courseTitle: 'Owned Cloud Phrasal Verbs',
            cardNumber: 21,
            questionText: 'Present participle in phrasal verbs',
            answerText: 'Used after prepositions',
          ),
        ],
        catalogCourseMatches: [
          CatalogCourseCardMatchSummary(
            courseId: 'c-catalog',
            courseTitle: 'TOEFL Speaking Pro',
            matchCount: 4,
            price: 90000,
            isBundleOnly: false,
          ),
        ],
      );

      await tester.pumpWidget(wrapWithApp(const CourseSearchScreen()));
      await tester.pumpAndSettle();

      // Switch to Search Cards tab
      await tester.tap(find.text('Search Cards'));
      await tester.pumpAndSettle();

      await tester.enterText(find.byType(TextField).first, 'present');
      // Wait for 350ms debounce + frame settle
      await tester.pump(const Duration(milliseconds: 400));
      await tester.pumpAndSettle();

      // Remote owned non-downloaded card & catalog match count both appear
      expect(find.text('Present participle in phrasal verbs'), findsOneWidget);
      expect(find.text('TOEFL Speaking Pro'), findsWidgets);
      expect(find.textContaining('4 matching card(s)'), findsOneWidget);
    });

    testWidgets('CoursesScreen on My Courses tab surfaces matching Catalog results when searching non-downloaded courses', (tester) async {
      final tabNotifier = ValueNotifier<int>(1); // Start directly on My Courses tab
      addTearDown(tabNotifier.dispose);

      await tester.pumpWidget(
        wrapWithApp(
          BlocProvider<CoursesBloc>(
            create: (_) => CoursesBloc(
              getCoursesAndPackagesUseCase: GetCoursesAndPackages(fakeCoursesRepo),
              downloadCourseUseCase: DownloadCourse(fakeCoursesRepo),
            ),
            child: CoursesScreen(tabNotifier: tabNotifier),
          ),
        ),
      );
      await tester.pumpAndSettle();

      // On My Courses tab, initially only Downloaded Grammar is shown
      expect(find.text('Downloaded Grammar'), findsOneWidget);
      expect(find.text('TOEFL Speaking Pro'), findsNothing);

      // Search for non-downloaded catalog course while staying on My Courses tab
      await tester.enterText(find.byType(TextField).first, 'TOEFL');
      await tester.pumpAndSettle();

      expect(find.text('Available in Catalog'), findsOneWidget);
      expect(find.text('TOEFL Speaking Pro'), findsOneWidget);
      expect(find.text('Ultimate IELTS Pack'), findsOneWidget);

      // Tapping CTA switches to Catalog tab keeping query active
      await tester.tap(find.text('Search all available courses'));
      await tester.pumpAndSettle();
      expect(find.text('TOEFL Speaking Pro'), findsOneWidget);
    });
  });
}

