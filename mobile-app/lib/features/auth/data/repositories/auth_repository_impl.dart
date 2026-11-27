import 'dart:async';
import 'dart:io';
import 'package:path_provider/path_provider.dart';
import 'package:path/path.dart' as p;
import 'package:mobile_app/core/database/database_helper.dart';
import 'package:mobile_app/core/error/exceptions.dart';
import 'package:mobile_app/core/error/failures.dart';
import 'package:mobile_app/core/services/image_cache_service.dart';
import 'package:mobile_app/core/usecase/usecase.dart';
import 'package:mobile_app/core/utils/image_url_resolver.dart';
import 'package:mobile_app/features/auth/data/datasources/auth_local_data_source.dart';
import 'package:mobile_app/features/auth/data/datasources/auth_remote_data_source.dart';
import 'package:mobile_app/features/auth/domain/entities/user.dart';
import 'package:mobile_app/features/auth/domain/repositories/auth_repository.dart';

class AuthRepositoryImpl implements AuthRepository {
  final AuthRemoteDataSource remoteDataSource;
  final AuthLocalDataSource localDataSource;
  final DatabaseHelper databaseHelper;
  final ImageCacheService? imageCacheService;

  AuthRepositoryImpl({
    required this.remoteDataSource,
    required this.localDataSource,
    required this.databaseHelper,
    this.imageCacheService,
  });

  @override
  Future<Either<Failure, (String captchaId, String imageBase64)>> getCaptcha() async {
    try {
      final captcha = await remoteDataSource.getCaptcha();
      return Right(captcha);
    } on ServerException catch (e) {
      return Left(ServerFailure(e.message, errorCode: e.errorCode));
    } catch (e) {
      return Left(ServerFailure(e.toString()));
    }
  }

  @override
  Future<Either<Failure, bool>> requestOtp({
    required String mobileNumber,
    required String captchaId,
    required String captchaAnswer,
  }) async {
    try {
      final success = await remoteDataSource.requestOtp(
        mobileNumber: mobileNumber,
        captchaId: captchaId,
        captchaAnswer: captchaAnswer,
      );
      return Right(success);
    } on ServerException catch (e) {
      return Left(ServerFailure(e.message, errorCode: e.errorCode));
    } catch (e) {
      return Left(ServerFailure(e.toString()));
    }
  }

  @override
  Future<Either<Failure, (String token, String refreshToken, String userStatus)>> verifyOtp({
    required String mobileNumber,
    required String otpCode,
  }) async {
    try {
      final result = await remoteDataSource.verifyOtp(
        mobileNumber: mobileNumber,
        otpCode: otpCode,
      );
      // Cache tokens locally
      await localDataSource.cacheTokens(token: result.$1, refreshToken: result.$2);

      // Cache minimal user profile immediately to prevent cold boot null states
      final existingUser = await localDataSource.getCachedUser();
      String activeId;
      if (existingUser == null) {
        activeId = 'user_${mobileNumber.replaceAll('+', '').replaceAll(' ', '')}';
        await localDataSource.cacheUserProfile(
          id: activeId,
          username: 'User_${mobileNumber.replaceAll('+', '').replaceAll(' ', '')}',
          mobileNumber: mobileNumber,
          createdAt: DateTime.now(),
        );
      } else {
        activeId = existingUser.id;
      }
      await databaseHelper.switchUser(activeId);

      return Right(result);
    } on ServerException catch (e) {
      return Left(ServerFailure(e.message, errorCode: e.errorCode));
    } catch (e) {
      return Left(ServerFailure(e.toString()));
    }
  }

  @override
  Future<Either<Failure, User>> getProfile() async {
    try {
      User profile = await remoteDataSource.getProfile();
      profile = await _flushPendingAvatarUpload(profile);

      await databaseHelper.switchUser(profile.id);
      await localDataSource.cacheUserProfile(
        id: profile.id,
        username: profile.username,
        mobileNumber: profile.mobileNumber,
        interests: profile.interests,
        educationalField: profile.educationalField,
        educationalLevel: profile.educationalLevel,
        createdAt: profile.createdAt,
        profilePictureUrl: profile.profilePictureUrl,
      );

      final pendingPath = await localDataSource.getPendingAvatarPath();
      if (profile.profilePictureUrl == null && pendingPath == null) {
        await localDataSource.cacheAvatarPath(null);
      }

      return Right(profile);
    } on ServerException catch (e) {
      if (e.errorCode != 'UNAUTHORIZED' && e.errorCode != 'INVALID_TOKEN' && e.errorCode != 'SESSION_EXPIRED') {
        final cached = await localDataSource.getCachedUser();
        if (cached != null) {
          await databaseHelper.switchUser(cached.id);
          return Right(cached);
        }
      }
      return Left(ServerFailure(e.message, errorCode: e.errorCode));
    } catch (e) {
      final cached = await localDataSource.getCachedUser();
      if (cached != null) {
        await databaseHelper.switchUser(cached.id);
        return Right(cached);
      }
      return Left(ServerFailure(e.toString()));
    }
  }

  @override
  Future<Either<Failure, User>> updateProfile({
    required String username,
    String? interests,
    String? educationalField,
    String? educationalLevel,
    File? profilePicture,
  }) async {
    try {
      String? remoteAvatarUrl;
      File? persistedLocalAvatar;
      bool queuedOfflineAvatar = false;

      if (profilePicture != null) {
        try {
          final appDir = await getApplicationDocumentsDirectory();
          final fileName = 'profile_avatar_${DateTime.now().millisecondsSinceEpoch}${p.extension(profilePicture.path)}';
          persistedLocalAvatar = await profilePicture.copy(p.join(appDir.path, fileName));
          await localDataSource.cacheAvatarPath(persistedLocalAvatar.path);
        } catch (_) {
          persistedLocalAvatar = profilePicture;
        }

        try {
          remoteAvatarUrl = await remoteDataSource.uploadAvatar(persistedLocalAvatar);
          await localDataSource.cachePendingAvatarPath(null);
          final resolved = resolveImageUrl(remoteAvatarUrl);
          if (resolved != null && imageCacheService != null) {
            await imageCacheService!.seedFromFile(resolved, persistedLocalAvatar);
          }
        } on NetworkException {
          // True connectivity outage: keep pending local upload to flush when online
          await localDataSource.cachePendingAvatarPath(persistedLocalAvatar.path);
          queuedOfflineAvatar = true;
        } on ServerException catch (e) {
          // Server rejected or failed the avatar upload (e.g. HTTP 4xx/5xx):
          // surface immediately instead of showing an ephemeral unsaved photo.
          return Left(ServerFailure(e.message, errorCode: e.errorCode));
        }
      }

      final profile = await remoteDataSource.updateProfile(
        username: username,
        interests: interests,
        educationalField: educationalField,
        educationalLevel: educationalLevel,
      );

      final finalAvatarUrl = remoteAvatarUrl ?? profile.profilePictureUrl;
      final updatedProfile = User(
        id: profile.id,
        username: profile.username,
        mobileNumber: profile.mobileNumber,
        interests: profile.interests,
        educationalField: profile.educationalField,
        educationalLevel: profile.educationalLevel,
        createdAt: profile.createdAt,
        profilePictureUrl: finalAvatarUrl,
      );

      if (!queuedOfflineAvatar && remoteAvatarUrl != null) {
        await localDataSource.cachePendingAvatarPath(null);
      }

      await databaseHelper.switchUser(updatedProfile.id);
      await localDataSource.cacheUserProfile(
        id: updatedProfile.id,
        username: updatedProfile.username,
        mobileNumber: updatedProfile.mobileNumber,
        interests: updatedProfile.interests,
        educationalField: updatedProfile.educationalField,
        educationalLevel: updatedProfile.educationalLevel,
        createdAt: updatedProfile.createdAt,
        profilePictureUrl: updatedProfile.profilePictureUrl,
      );

      return Right(updatedProfile);
    } on ServerException catch (e) {
      return Left(ServerFailure(e.message, errorCode: e.errorCode));
    } catch (e) {
      return Left(ServerFailure(e.toString()));
    }
  }

  Future<User> _flushPendingAvatarUpload(User profile) async {
    final pendingPath = await localDataSource.getPendingAvatarPath();
    if (pendingPath == null) return profile;

    final file = File(pendingPath);
    if (!await file.exists()) {
      await localDataSource.cachePendingAvatarPath(null);
      return profile;
    }

    try {
      final uploadedUrl = await remoteDataSource.uploadAvatar(file);
      await localDataSource.cachePendingAvatarPath(null);
      await localDataSource.cacheAvatarPath(file.path);
      final resolved = resolveImageUrl(uploadedUrl);
      if (resolved != null && imageCacheService != null) {
        await imageCacheService!.seedFromFile(resolved, file);
      }
      return User(
        id: profile.id,
        username: profile.username,
        mobileNumber: profile.mobileNumber,
        interests: profile.interests,
        educationalField: profile.educationalField,
        educationalLevel: profile.educationalLevel,
        createdAt: profile.createdAt,
        profilePictureUrl: uploadedUrl,
      );
    } on NetworkException {
      // Keep queued until connectivity stabilizes
      return profile;
    } on ServerException {
      return profile;
    } catch (_) {
      return profile;
    }
  }

  @override
  Future<Either<Failure, bool>> checkTermsAccepted() async {
    try {
      final accepted = await localDataSource.isTermsAccepted();
      return Right(accepted);
    } catch (e) {
      return Left(CacheFailure(e.toString()));
    }
  }

  @override
  Future<Either<Failure, bool>> acceptTerms() async {
    try {
      await localDataSource.cacheTermsAccepted(true);
      return const Right(true);
    } catch (e) {
      return Left(CacheFailure(e.toString()));
    }
  }

  @override
  Future<Either<Failure, bool>> logout() async {
    try {
      await localDataSource.clearCache();
      await databaseHelper.switchUser(null);
      await databaseHelper.closeAll();
      return const Right(true);
    } catch (e) {
      return Left(CacheFailure(e.toString()));
    }
  }
}
