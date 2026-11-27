using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using LeitnerPlatform.Data;
using LeitnerPlatform.Core.Entities;


namespace LeitnerPlatform.API.Controllers.v1
{
    [Authorize]
    [ApiController]
    [Route("api/v1/courses")]
    [EnableRateLimiting("GeneralRateLimit")]
    public class CourseController : ControllerBase
    {
        private readonly LeitnerDbContext _context;

        public CourseController(LeitnerDbContext context)
        {
            _context = context;
        }

        private Guid GetUserId()
        {
            var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                            ?? User.FindFirst("sub")?.Value;

            if (Guid.TryParse(userIdStr, out var id))
            {
                return id;
            }

            return Guid.Empty;
        }

        private async Task<(List<Course> Courses, List<Guid> CompletedPurchases)> GetVisibleCatalogCoursesAsync(
            Guid userId,
            string? platform,
            bool includePublishedPackageBundleCourses = false)
        {
            var completedPurchases = new List<Guid>();

            if (userId != Guid.Empty)
            {
                // Get user's completed purchases first, so archived-but-purchased courses can
                // still be included below (buyers keep access even after a course is archived).
                completedPurchases = await _context.Purchases
                    .AsNoTracking()
                    .Where(p => p.UserId == userId && p.Status == "COMPLETED")
                    .Select(p => p.CourseId)
                    .ToListAsync();
            }

            var targetPlatform = ResolveTargetPlatform(platform);
            var clientBuildNumber = ResolveClientBuildNumber();

            // Catalog = published, non-archived, non-bundle-only courses (visible to everyone),
            // plus any course this user has purchased even if it has since been archived/unpublished/bundle-only.
            var courses = await _context.Courses
                .AsNoTracking()
                .Where(c => (c.IsPublished && !c.IsArchived && !c.IsBundleOnly) || completedPurchases.Contains(c.Id))
                .OrderBy(c => c.Title)
                .ToListAsync();

            courses = FilterCoursesForClient(courses, completedPurchases, targetPlatform, clientBuildNumber);

            if (includePublishedPackageBundleCourses)
            {
                var existingIds = courses.Select(c => c.Id).ToHashSet();
                var packages = await _context.CoursePackages
                    .AsNoTracking()
                    .Where(p => p.IsPublished && !p.IsArchived)
                    .Include(p => p.Items)
                        .ThenInclude(i => i.Course)
                    .ToListAsync();

                var visibleBundleCourses = packages
                    .Where(pkg =>
                        pkg.MinBuildNumber <= clientBuildNumber &&
                        (string.IsNullOrEmpty(targetPlatform) ||
                         string.IsNullOrEmpty(pkg.AllowedPlatforms) ||
                         MatchesPlatform(pkg.AllowedPlatforms, targetPlatform)))
                    .SelectMany(pkg => pkg.Items)
                    .Where(i => i.Course != null && !i.Course.IsArchived && (i.Course.IsPublished || i.Course.IsBundleOnly))
                    .Where(i => i.Course!.MinBuildNumber <= clientBuildNumber)
                    .Select(i => i.Course!)
                    .Where(c => !existingIds.Contains(c.Id))
                    .GroupBy(c => c.Id)
                    .Select(g => g.First())
                    .ToList();

                courses.AddRange(visibleBundleCourses);
            }

            return (courses, completedPurchases);
        }

        private string? ResolveTargetPlatform(string? platform)
        {
            var targetPlatform = platform?.Trim().ToLower();
            if (string.IsNullOrEmpty(targetPlatform) && Request?.Headers.TryGetValue("X-App-Platform", out var headerPlatform) == true)
            {
                targetPlatform = headerPlatform.ToString().Trim().ToLower();
            }
            return targetPlatform;
        }

        private int ResolveClientBuildNumber()
        {
            if (Request?.Headers.TryGetValue("X-App-Build-Number", out var headerBuild) == true &&
                int.TryParse(headerBuild.ToString().Trim(), out var parsedBuild))
            {
                return parsedBuild;
            }
            return 0;
        }

        private static bool MatchesPlatform(string? allowedPlatforms, string targetPlatform)
        {
            if (string.IsNullOrWhiteSpace(allowedPlatforms) ||
                string.Equals(allowedPlatforms, "none", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return allowedPlatforms
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(p => p.Equals(targetPlatform, StringComparison.OrdinalIgnoreCase) ||
                          (targetPlatform == "premium" && p.Equals("zarinpal", StringComparison.OrdinalIgnoreCase)) ||
                          (targetPlatform == "direct" && p.Equals("zarinpal", StringComparison.OrdinalIgnoreCase)));
        }

        private static List<Course> FilterCoursesForClient(
            List<Course> courses,
            List<Guid> completedPurchases,
            string? targetPlatform,
            int clientBuildNumber)
        {
            if (!string.IsNullOrEmpty(targetPlatform))
            {
                courses = courses.Where(c =>
                    completedPurchases.Contains(c.Id) ||
                    MatchesPlatform(c.AllowedPlatforms, targetPlatform)
                ).ToList();
            }
            else
            {
                courses = courses.Where(c =>
                    completedPurchases.Contains(c.Id) ||
                    (!string.Equals(c.AllowedPlatforms, "none", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(c.AllowedPlatforms))
                ).ToList();
            }

            return courses.Where(c =>
                completedPurchases.Contains(c.Id) ||
                c.MinBuildNumber <= clientBuildNumber
            ).ToList();
        }

        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> GetCourses([FromQuery] string? platform = null)
        {
            var userId = GetUserId();
            var (courses, completedPurchases) = await GetVisibleCatalogCoursesAsync(userId, platform);

            var result = courses.Select(c =>
            {
                var isPurchased = (c.Price == 0 && !c.IsBundleOnly) || completedPurchases.Contains(c.Id);
                
                // Formulate absolute or relative download URL if purchased
                string? downloadUrl = null;
                if (isPurchased && !string.IsNullOrEmpty(c.DownloadUrl))
                {
                    var request = HttpContext.Request;
                    downloadUrl = $"{request.Scheme}://{request.Host}{c.DownloadUrl}";
                }

                return new
                {
                    id = c.Id,
                    title = c.Title,
                    description = c.Description,
                    category = c.Category,
                    difficulty = c.Difficulty,
                    price = c.Price,
                    card_count = c.CardCount,
                    image_url = c.ImageUrl,
                    is_purchased = isPurchased,
                    download_url = downloadUrl,
                    version = c.Version,
                    checksum_sha256 = c.ChecksumSha256,
                    updated_at = c.UpdatedAt,
                    is_critical_update = c.IsCriticalUpdate,
                    is_archived = c.IsArchived,
                    is_bundle_only = c.IsBundleOnly,
                    allowed_platforms = c.AllowedPlatforms,
                    min_build_number = c.MinBuildNumber,
                    bazaar_sku = c.BazaarSku
                };
            });

            return Ok(result);
        }

        [AllowAnonymous]
        [HttpGet("search-cards")]
        public async Task<IActionResult> SearchCards(
            [FromQuery] string? q = null,
            [FromQuery] Guid? courseId = null,
            [FromQuery] string? platform = null,
            [FromQuery] int limit = 50)
        {
            var trimmed = (q ?? string.Empty).Trim();
            var isNumeric = int.TryParse(trimmed, out var parsedCardNumber);
            if (!isNumeric && trimmed.Length < 2)
            {
                return Ok(new
                {
                    owned_cards = Array.Empty<object>(),
                    catalog_course_matches = Array.Empty<object>()
                });
            }

            limit = Math.Clamp(limit, 1, 100);
            var userId = GetUserId();
            var (accessibleCourses, completedPurchases) = await GetVisibleCatalogCoursesAsync(
                userId,
                platform,
                includePublishedPackageBundleCourses: true);

            // Also treat courses belonging to any completed PackagePurchase as owned
            var ownedViaPackageIds = new HashSet<Guid>();
            if (userId != Guid.Empty)
            {
                var purchasedPackageIds = await _context.PackagePurchases
                    .AsNoTracking()
                    .Where(pp => pp.UserId == userId && pp.Status == "COMPLETED")
                    .Select(pp => pp.PackageId)
                    .ToListAsync();

                if (purchasedPackageIds.Count > 0)
                {
                    var pkgCourseIds = await _context.CoursePackageItems
                        .AsNoTracking()
                        .Where(i => purchasedPackageIds.Contains(i.PackageId))
                        .Select(i => i.CourseId)
                        .ToListAsync();
                    foreach (var id in pkgCourseIds)
                    {
                        ownedViaPackageIds.Add(id);
                    }
                }
            }

            if (courseId.HasValue)
            {
                accessibleCourses = accessibleCourses.Where(c => c.Id == courseId.Value).ToList();
            }

            if (accessibleCourses.Count == 0)
            {
                return Ok(new
                {
                    owned_cards = Array.Empty<object>(),
                    catalog_course_matches = Array.Empty<object>()
                });
            }

            var courseLookup = accessibleCourses.ToDictionary(c => c.Id);
            var ownedCourseIds = accessibleCourses
                .Where(c => (c.Price == 0 && !c.IsBundleOnly) ||
                            completedPurchases.Contains(c.Id) ||
                            ownedViaPackageIds.Contains(c.Id))
                .Select(c => c.Id)
                .ToHashSet();
            var unownedCourseIds = accessibleCourses
                .Where(c => !ownedCourseIds.Contains(c.Id))
                .Select(c => c.Id)
                .ToHashSet();

            var lowerQuery = trimmed.ToLowerInvariant();
            var tokens = lowerQuery
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct()
                .ToArray();

            var accessibleIds = courseLookup.Keys.ToList();
            IQueryable<Card> matchingQuery = _context.Cards
                .AsNoTracking()
                .Where(c => accessibleIds.Contains(c.CourseId));

            if (isNumeric)
            {
                matchingQuery = matchingQuery.Where(c =>
                    c.CardNumber == parsedCardNumber ||
                    c.QuestionText.ToLower().Contains(lowerQuery) ||
                    c.AnswerText.ToLower().Contains(lowerQuery));
            }
            else if (tokens.Length == 1)
            {
                var token = tokens[0];
                matchingQuery = matchingQuery.Where(c =>
                    c.QuestionText.ToLower().Contains(token) ||
                    c.AnswerText.ToLower().Contains(token));
            }
            else
            {
                foreach (var token in tokens)
                {
                    var localToken = token;
                    matchingQuery = matchingQuery.Where(c =>
                        c.QuestionText.ToLower().Contains(localToken) ||
                        c.AnswerText.ToLower().Contains(localToken));
                }
            }

            var ownedCardMatches = ownedCourseIds.Count == 0
                ? new List<object>()
                : (await matchingQuery
                    .Where(c => ownedCourseIds.Contains(c.CourseId))
                    .OrderBy(c => c.CardNumber)
                    .Take(limit)
                    .Select(c => new
                    {
                        c.CourseId,
                        c.CardNumber,
                        c.QuestionText,
                        c.AnswerText
                    })
                    .ToListAsync())
                    .Select(c => (object)new
                    {
                        course_id = c.CourseId,
                        course_title = courseLookup.TryGetValue(c.CourseId, out var course) ? course.Title : string.Empty,
                        card_number = c.CardNumber,
                        question_text = c.QuestionText,
                        answer_text = c.AnswerText
                    })
                    .ToList();

            var catalogCourseMatches = unownedCourseIds.Count == 0
                ? new List<object>()
                : (await matchingQuery
                    .Where(c => unownedCourseIds.Contains(c.CourseId))
                    .GroupBy(c => c.CourseId)
                    .Select(g => new
                    {
                        CourseId = g.Key,
                        MatchCount = g.Count()
                    })
                    .ToListAsync())
                    .Where(g => courseLookup.ContainsKey(g.CourseId))
                    .OrderByDescending(g => g.MatchCount)
                    .Select(g =>
                    {
                        var course = courseLookup[g.CourseId];
                        return (object)new
                        {
                            course_id = course.Id,
                            course_title = course.Title,
                            match_count = g.MatchCount,
                            price = course.Price,
                            is_bundle_only = course.IsBundleOnly
                        };
                    })
                    .ToList();

            return Ok(new
            {
                owned_cards = ownedCardMatches,
                catalog_course_matches = catalogCourseMatches
            });
        }

        [HttpPost("{id}/download-token")]
        public async Task<IActionResult> RequestDownloadToken(Guid id)
        {
            var userId = GetUserId();
            if (userId == Guid.Empty)
            {
                return Unauthorized(new { success = false, message = "User not found or token invalid." });
            }

            var course = await _context.Courses.FindAsync(id);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            // Verify access (either course is free or user has purchased it). Purchasers keep
            // download access even if the course was later archived/unpublished; non-purchasers
            // cannot access an unpublished or archived course at all.
            var hasPurchase = await _context.Purchases.AnyAsync(p =>
                p.UserId == userId && p.CourseId == id && p.Status == "COMPLETED");
            var hasAccess = hasPurchase || (course.IsPublished && !course.IsArchived && course.Price == 0);

            if (!course.IsPublished && !hasPurchase)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            if (!hasAccess)
            {
                return StatusCode(403, new
                {
                    success = false,
                    error_code = "PURCHASE_REQUIRED",
                    message = "You must purchase this course before downloading."
                });
            }

            // Guard against courses whose metadata exists (and is published) but whose
            // package file is missing/not yet uploaded to wwwroot - avoids the client
            // reaching 100% "download" of a broken/missing file with a confusing error.
            if (string.IsNullOrEmpty(course.DownloadUrl))
            {
                return StatusCode(503, new
                {
                    success = false,
                    error_code = "PACKAGE_NOT_AVAILABLE",
                    message = "This course's content package is not available yet. Please try again later."
                });
            }

            var relativePackagePath = course.DownloadUrl.TrimStart('/').Replace('/', System.IO.Path.DirectorySeparatorChar);
            var wwwrootPath = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "wwwroot");
            var absolutePackagePath = System.IO.Path.Combine(wwwrootPath, relativePackagePath);
            var packageFileExists = System.IO.File.Exists(absolutePackagePath);
            if (!packageFileExists)
            {
                return StatusCode(503, new
                {
                    success = false,
                    error_code = "PACKAGE_NOT_AVAILABLE",
                    message = "This course's content package has not been uploaded yet or is temporarily unavailable on the server. Please try again later."
                });
            }

            string? checksum = course.ChecksumSha256;
            if (string.IsNullOrEmpty(checksum))
            {
                try
                {
                    using var sha256 = System.Security.Cryptography.SHA256.Create();
                    using var stream = System.IO.File.OpenRead(absolutePackagePath);
                    var hashBytes = await sha256.ComputeHashAsync(stream);
                    checksum = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
                    course.ChecksumSha256 = checksum;
                    await _context.SaveChangesAsync();
                }
                catch
                {
                    // Fall back to existing value if disk read fails
                }
            }

            var request = HttpContext.Request;
            var scheme = request.Headers.TryGetValue("X-Forwarded-Proto", out var proto) && !string.IsNullOrEmpty(proto)
                ? proto.ToString()
                : (request.Host.Host.Contains("rightlearn.ir", StringComparison.OrdinalIgnoreCase) ? "https" : request.Scheme);
            var absoluteDownloadUrl = $"{scheme}://{request.Host}{course.DownloadUrl}";
            var tempToken = $"temp_sec_token_{Guid.NewGuid().ToString("N").Substring(0, 12)}";

            return Ok(new
            {
                success = true,
                download_url = absoluteDownloadUrl,
                token = tempToken,
                checksum = checksum,
                version = course.Version,
                is_critical_update = course.IsCriticalUpdate
            });
        }

        [HttpPost("reports")]
        public async Task<IActionResult> SubmitReport([FromBody] SubmitReportInput input)
        {
            var userId = GetUserId();
            if (userId == Guid.Empty)
            {
                return Unauthorized(new { success = false, message = "User not found or token invalid." });
            }

            var course = await _context.Courses.FindAsync(input.CourseId);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            var user = await _context.Users.FindAsync(userId);
            var mobileNumber = user?.MobileNumber ?? string.Empty;

            var report = new FlashcardReport
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                UserMobileNumber = mobileNumber,
                CourseId = input.CourseId,
                CardNumber = input.CardNumber,
                ReportText = input.ReportText ?? string.Empty,
                SubmittedAt = DateTime.UtcNow,
                Status = "PENDING"
            };

            await _context.FlashcardReports.AddAsync(report);
            await _context.SaveChangesAsync();

            return Ok(new { success = true, message = "Report submitted successfully.", report_id = report.Id });
        }
    }

    public class SubmitReportInput
    {
        public Guid CourseId { get; set; }
        public int CardNumber { get; set; }
        public string ReportText { get; set; } = string.Empty;
    }
}

