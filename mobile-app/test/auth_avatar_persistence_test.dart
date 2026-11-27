import 'dart:io';

import 'package:dio/dio.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_app/core/database/database_helper.dart';
import 'package:mobile_app/core/error/exceptions.dart';
import 'package:mobile_app/core/error/failures.dart';
import 'package:mobile_app/core/network/dio_client.dart';
import 'package:mobile_app/core/services/image_cache_service.dart';
import 'package:mobile_app/core/services/storage_service.dart';
import 'package:mobile_app/features/auth/data/datasources/auth_local_data_source.dart';
import 'package:mobile_app/features/auth/data/datasources/auth_remote_data_source.dart';
import 'package:mobile_app/features/auth/data/models/user_model.dart';
import 'package:mobile_app/features/auth/data/repositories/auth_repository_impl.dart';
import 'package:mobile_app/features/config/data/datasources/config_remote_data_source.dart';
import 'package:mobile_app/features/config/data/repositories/config_repository_impl.dart';
import 'package:mobile_app/features/config/domain/entities/remote_config.dart';
import 'package:shared_preferences/shared_preferences.dart';

class _MemStorage implements StorageService {
  final Map<String, String> _map = {};

  @override
  Future<void> deleteSecure(String key) async => _map.remove(key);

  @override
  Future<String?> readSecure(String key) async => _map[key];

  @override
  Future<void> writeSecure(String key, String value) async => _map[key] = value;
}

class _FakeAuthRemoteDataSource implements AuthRemoteDataSource {
  Exception? uploadError;
  String uploadedAvatarUrl = '/uploads/avatars/avatar_uploaded.png';
  int uploadCallCount = 0;
  UserModel serverProfile = UserModel(
    id: 'user-1',
    username: 'ali',
    mobileNumber: '+989120000001',
    createdAt: DateTime(2026, 1, 1),
  );

  @override
  Future<String> uploadAvatar(File file) async {
    uploadCallCount++;
    if (uploadError != null) throw uploadError!;
    serverProfile = UserModel(
      id: serverProfile.id,
      username: serverProfile.username,
      mobileNumber: serverProfile.mobileNumber,
      profilePictureUrl: uploadedAvatarUrl,
      createdAt: serverProfile.createdAt,
    );
    return uploadedAvatarUrl;
  }

  @override
  Future<UserModel> getProfile() async => serverProfile;

  @override
  Future<UserModel> updateProfile({
    required String username,
    String? interests,
    String? educationalField,
    String? educationalLevel,
  }) async {
    serverProfile = UserModel(
      id: serverProfile.id,
      username: username,
      mobileNumber: serverProfile.mobileNumber,
      interests: interests,
      educationalField: educationalField,
      educationalLevel: educationalLevel,
      profilePictureUrl: serverProfile.profilePictureUrl,
      createdAt: serverProfile.createdAt,
    );
    return serverProfile;
  }

  @override
  Future<void> deleteAvatar() async {}

  @override
  Future<(String, String)> getCaptcha() async => ('c1', '');

  @override
  Future<bool> requestOtp({
    required String mobileNumber,
    required String captchaId,
    required String captchaAnswer,
  }) async =>
      true;

  @override
  Future<(String, String, String)> verifyOtp({
    required String mobileNumber,
    required String otpCode,
  }) async =>
      ('tok', 'ref', 'EXISTING');
}

class _FakeConfigRemote implements ConfigRemoteDataSource {
  final RemoteConfig responseConfig;
  _FakeConfigRemote(this.responseConfig);

  @override
  Future<RemoteConfig> getRemoteConfig() async => responseConfig;
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  late Directory tempDir;

  setUp(() async {
    SharedPreferences.setMockInitialValues({});
    tempDir = await Directory.systemTemp.createTemp('auth_avatar_repo_test_');
  });

  tearDown(() async {
    if (await tempDir.exists()) {
      await tempDir.delete(recursive: true);
    }
  });

  group('AuthRepositoryImpl avatar error handling & offline queue', () {
    test('surfaces ServerFailure when uploadAvatar returns server error instead of silently swallowing it', () async {
      final prefs = await SharedPreferences.getInstance();
      final storage = _MemStorage();
      final localDs = AuthLocalDataSourceImpl(storageService: storage, sharedPreferences: prefs);
      final remoteDs = _FakeAuthRemoteDataSource()
        ..uploadError = const ServerException('Permission denied', errorCode: 'SERVER_ERROR');

      final repo = AuthRepositoryImpl(
        remoteDataSource: remoteDs,
        localDataSource: localDs,
        databaseHelper: DatabaseHelper(storage),
      );

      final avatarFile = File('${tempDir.path}/avatar.png')
        ..writeAsBytesSync([0x89, 0x50, 0x4E, 0x47]);

      final res = await repo.updateProfile(username: 'ali', profilePicture: avatarFile);
      expect(res.isLeft, isTrue);
      res.fold(
        (failure) {
          expect(failure, isA<ServerFailure>());
          expect(failure.message, 'Permission denied');
        },
        (_) => fail('Expected ServerFailure when avatar upload throws ServerException'),
      );
      expect(await localDs.getPendingAvatarPath(), isNull);
    });

    test('queues pending avatar on NetworkException and flushes automatically in getProfile when back online', () async {
      final prefs = await SharedPreferences.getInstance();
      final storage = _MemStorage();
      final localDs = AuthLocalDataSourceImpl(storageService: storage, sharedPreferences: prefs);
      final remoteDs = _FakeAuthRemoteDataSource()
        ..uploadError = const NetworkException('Offline');
      final cacheService = ImageCacheService(
        dio: Dio(),
        directoryProvider: () async => Directory('${tempDir.path}/img_cache'),
      );

      final repo = AuthRepositoryImpl(
        remoteDataSource: remoteDs,
        localDataSource: localDs,
        databaseHelper: DatabaseHelper(storage),
        imageCacheService: cacheService,
      );

      final avatarFile = File('${tempDir.path}/queued_avatar.png')
        ..writeAsBytesSync([0x89, 0x50, 0x4E, 0x47]);

      final updateRes = await repo.updateProfile(username: 'ali', profilePicture: avatarFile);
      expect(updateRes.isRight, isTrue);
      expect(await localDs.getPendingAvatarPath(), avatarFile.path);

      // Simulate connectivity restored and profile refresh running
      remoteDs.uploadError = null;
      final getRes = await repo.getProfile();
      expect(getRes.isRight, isTrue);
      getRes.fold(
        (_) => fail('Expected profile'),
        (user) => expect(user.profilePictureUrl, '/uploads/avatars/avatar_uploaded.png'),
      );
      expect(await localDs.getPendingAvatarPath(), isNull);
      expect(remoteDs.uploadCallCount, 2);
    });
  });

  group('ConfigRepositoryImpl HTTPS downgrade protection', () {
    test('blocks http:// remote config endpoint from downgrading an https:// DioClient', () async {
      final prefs = await SharedPreferences.getInstance();
      final dioClient = DioClient(
        dio: Dio(),
        storageService: _MemStorage(),
        baseUrl: 'https://api.rightlearn.ir/api/v1',
      );
      final repo = ConfigRepositoryImpl(
        remoteDataSource: _FakeConfigRemote(
          const RemoteConfig(
            maintenanceMode: false,
            apiServer: 'http://api.rightlearn.ir/api/v1',
            contentServer: 'http://api.rightlearn.ir/api/v1',
            bannerServer: 'http://api.rightlearn.ir/api/v1',
            enableAiTutor: false,
            enableCustomThemes: true,
            enableSearchV2: true,
            rotationIntervalSeconds: 4,
            maxBannerCount: 5,
          ),
        ),
        sharedPreferences: prefs,
        dioClient: dioClient,
      );

      await repo.getRemoteConfig();
      expect(dioClient.dio.options.baseUrl, 'https://api.rightlearn.ir/api/v1/');
    });
  });
}
