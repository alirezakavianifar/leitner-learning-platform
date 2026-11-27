import 'package:dio/dio.dart';
import 'package:mobile_app/core/network/dio_client.dart';
import 'package:mobile_app/features/courses/data/models/course_model.dart';
import 'package:mobile_app/features/courses/data/models/course_package_model.dart';
import 'package:mobile_app/features/courses/domain/entities/remote_card_search_result.dart';

abstract class CoursesRemoteDataSource {
  Future<List<CourseModel>> getCourses();
  Future<List<CoursePackageModel>> getPackages();
  Future<Map<String, dynamic>> getDownloadToken(String courseId);
  Future<RemoteCardSearchResult> searchCardsRemote(String query, {String? courseId, int limit = 50});
}

class CoursesRemoteDataSourceImpl implements CoursesRemoteDataSource {
  final DioClient dioClient;

  CoursesRemoteDataSourceImpl({required this.dioClient});

  @override
  Future<List<CourseModel>> getCourses() async {
    final response = await dioClient.dio.get('/courses');
    if (response.statusCode == 200) {
      final List<dynamic> data = response.data;
      return data.map((json) => CourseModel.fromJson(json)).toList();
    } else {
      throw DioException(
        requestOptions: response.requestOptions,
        response: response,
      );
    }
  }

  @override
  Future<List<CoursePackageModel>> getPackages() async {
    try {
      final response = await dioClient.dio.get('/packages');
      if (response.statusCode == 200 && response.data != null) {
        final List<dynamic> data = response.data is List ? response.data : [];
        return data.map((json) => CoursePackageModel.fromJson(json)).toList();
      }
      return [];
    } on DioException catch (e) {
      if (e.response?.statusCode == 404) {
        return [];
      }
      rethrow;
    } catch (_) {
      return [];
    }
  }

  @override
  Future<Map<String, dynamic>> getDownloadToken(String courseId) async {
    final response = await dioClient.dio.post('/courses/$courseId/download-token');
    if (response.statusCode == 200) {
      return response.data as Map<String, dynamic>;
    } else {
      throw DioException(
        requestOptions: response.requestOptions,
        response: response,
      );
    }
  }

  @override
  Future<RemoteCardSearchResult> searchCardsRemote(
    String query, {
    String? courseId,
    int limit = 50,
  }) async {
    final response = await dioClient.dio.get(
      '/courses/search-cards',
      queryParameters: {
        'q': query,
        if (courseId != null && courseId.isNotEmpty) 'courseId': courseId,
        'limit': limit,
      },
    );
    if (response.statusCode == 200 && response.data is Map<String, dynamic>) {
      return RemoteCardSearchResult.fromJson(response.data as Map<String, dynamic>);
    }
    return const RemoteCardSearchResult();
  }
}

