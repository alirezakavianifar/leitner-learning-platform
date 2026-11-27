using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using LeitnerPlatform.Core.Entities;
using LeitnerPlatform.Core.Events;
using LeitnerPlatform.Core.Interfaces;
using LeitnerPlatform.Data;

namespace LeitnerPlatform.API.Controllers.v1
{
    [Authorize(Roles = "Admin")]
    [ApiController]
    [Route("api/v1/admin")]
    [EnableRateLimiting("AdminRateLimit")]
    public class AdminController : ControllerBase
    {
        private readonly LeitnerDbContext _context;
        private readonly IEventBus _eventBus;
        private readonly IAuditLogService _auditLogService;
        private readonly ILogger<AdminController> _logger;

        public AdminController(LeitnerDbContext context, IEventBus eventBus, IAuditLogService auditLogService, ILogger<AdminController> logger)
        {
            _context = context;
            _eventBus = eventBus;
            _auditLogService = auditLogService;
            _logger = logger;
        }

        // Helper to get active admin username
        private string GetAdminUsername()
        {
            return User.FindFirst(ClaimTypes.Name)?.Value ?? "unknown_admin";
        }

        #region Dashboard & Analytics

        [HttpGet("dashboard/stats")]
        public async Task<IActionResult> GetDashboardStats()
        {
            var usersCount = await _context.Users.CountAsync();
            var coursesCount = await _context.Courses.CountAsync();
            var singlePurchasesCount = await _context.Purchases.CountAsync(p => p.Status == "COMPLETED" && (p.PaymentProvider == null || !p.PaymentProvider.EndsWith("_BUNDLE")));
            var packagePurchasesCount = await _context.PackagePurchases.CountAsync(p => p.Status == "COMPLETED");
            var purchasesCount = singlePurchasesCount + packagePurchasesCount;
            var pendingReportsCount = await _context.FlashcardReports.CountAsync(r => r.Status == "PENDING");
            var activeProgressCardsCount = await _context.LeitnerProgresses.CountAsync();

            return Ok(new
            {
                success = true,
                stats = new
                {
                    users_count = usersCount,
                    courses_count = coursesCount,
                    purchases_count = purchasesCount,
                    pending_reports_count = pendingReportsCount,
                    active_learning_cards = activeProgressCardsCount
                }
            });
        }

        #endregion

        #region User Management

        [HttpGet("users")]
        public async Task<IActionResult> GetUsers([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 15)
        {
            var query = _context.Users.AsQueryable();

            if (!string.IsNullOrEmpty(search))
            {
                var cleanSearch = search.Trim().ToLower();
                query = query.Where(u => u.Username.ToLower().Contains(cleanSearch) || u.MobileNumber.Contains(cleanSearch));
            }

            var totalUsers = await query.CountAsync();
            var users = await query
                .OrderByDescending(u => u.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(new
            {
                success = true,
                total_count = totalUsers,
                page = page,
                page_size = pageSize,
                users = users
            });
        }

        [HttpGet("users/{id}")]
        public async Task<IActionResult> GetUserById(Guid id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User not found." });
            }

            var purchases = await _context.Purchases
                .Where(p => p.UserId == id)
                .Join(_context.Courses, p => p.CourseId, c => c.Id, (p, c) => new
                {
                    purchase_id = p.Id,
                    course_id = c.Id,
                    course_title = c.Title,
                    status = p.Status,
                    purchased_at = p.PurchasedAt,
                    payment_provider = p.PaymentProvider
                })
                .ToListAsync();

            var packagePurchases = await _context.PackagePurchases
                .Where(p => p.UserId == id)
                .Join(_context.CoursePackages, p => p.PackageId, pkg => pkg.Id, (p, pkg) => new
                {
                    purchase_id = p.Id,
                    package_id = pkg.Id,
                    package_title = pkg.Title,
                    status = p.Status,
                    purchased_at = p.PurchasedAt,
                    payment_provider = p.PaymentProvider,
                    amount_paid = p.AmountPaid
                })
                .ToListAsync();

            return Ok(new
            {
                success = true,
                user = user,
                purchases = purchases,
                package_purchases = packagePurchases
            });
        }

        [HttpPut("users/{id}")]
        public async Task<IActionResult> UpdateUser(Guid id, [FromBody] AdminUserUpdateInput input)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User not found." });
            }

            var beforeJson = JsonSerializer.Serialize(user);

            user.Username = input.Username ?? user.Username;
            user.Interests = input.Interests;
            user.EducationalField = input.EducationalField;
            user.EducationalLevel = input.EducationalLevel;
            user.IsAdmin = input.IsAdmin ?? user.IsAdmin;

            _context.Entry(user).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(user);
            await _auditLogService.LogActionAsync(GetAdminUsername(), "UPDATE_USER", $"User:{id}", beforeJson, afterJson);

            return Ok(new { success = true, message = "User profile updated successfully.", user });
        }

        #endregion

        #region Course Access & Purchases

        private IQueryable<AdminPurchaseDto> BuildUnifiedPurchasesQuery(
            string? search,
            string? status,
            string? gateway,
            Guid? courseId,
            DateTime? fromDate,
            DateTime? toDate)
        {
            var coursePurchases = _context.Purchases
                .Join(_context.Users, p => p.UserId, u => u.Id, (p, u) => new { p, u })
                .Join(_context.Courses, pu => pu.p.CourseId, c => c.Id, (pu, c) => new AdminPurchaseDto
                {
                    purchase_id = pu.p.Id,
                    user_id = pu.u.Id,
                    username = pu.u.Username,
                    mobile_number = pu.u.MobileNumber,
                    course_id = c.Id,
                    course_title = (pu.p.PaymentProvider != null && pu.p.PaymentProvider.EndsWith("_BUNDLE"))
                        ? (c.Title + " (شامل در بسته)")
                        : c.Title,
                    course_price = (pu.p.PaymentProvider != null && pu.p.PaymentProvider.EndsWith("_BUNDLE"))
                        ? 0m
                        : c.Price,
                    payment_provider = pu.p.PaymentProvider,
                    transaction_id = pu.p.TransactionId,
                    status = pu.p.Status,
                    purchased_at = pu.p.PurchasedAt
                });

            var packagePurchases = _context.PackagePurchases
                .Join(_context.Users, p => p.UserId, u => u.Id, (p, u) => new { p, u })
                .Join(_context.CoursePackages, pu => pu.p.PackageId, pkg => pkg.Id, (pu, pkg) => new AdminPurchaseDto
                {
                    purchase_id = pu.p.Id,
                    user_id = pu.u.Id,
                    username = pu.u.Username,
                    mobile_number = pu.u.MobileNumber,
                    course_id = pkg.Id,
                    course_title = "📦 [بسته] " + pkg.Title,
                    course_price = pu.p.AmountPaid,
                    payment_provider = pu.p.PaymentProvider,
                    transaction_id = pu.p.TransactionId,
                    status = pu.p.Status,
                    purchased_at = pu.p.PurchasedAt
                });

            var query = coursePurchases.Concat(packagePurchases);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var cleanSearch = search.Trim().ToLower();
                query = query.Where(x =>
                    (x.mobile_number != null && x.mobile_number.Contains(cleanSearch)) ||
                    (x.username != null && x.username.ToLower().Contains(cleanSearch)) ||
                    (x.transaction_id != null && x.transaction_id.ToLower().Contains(cleanSearch)) ||
                    (x.course_title != null && x.course_title.ToLower().Contains(cleanSearch)));
            }

            if (!string.IsNullOrWhiteSpace(status) && status.ToUpper() != "ALL")
            {
                var st = status.Trim().ToUpper();
                query = query.Where(x => x.status == st);
            }

            if (!string.IsNullOrWhiteSpace(gateway) && gateway.ToUpper() != "ALL")
            {
                var gw = gateway.Trim().ToUpper();
                query = query.Where(x => x.payment_provider != null && x.payment_provider.ToUpper().Contains(gw));
            }

            if (courseId.HasValue && courseId.Value != Guid.Empty)
            {
                query = query.Where(x => x.course_id == courseId.Value);
            }

            if (fromDate.HasValue)
            {
                var fromUtc = fromDate.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(fromDate.Value, DateTimeKind.Utc)
                    : fromDate.Value.ToUniversalTime();
                query = query.Where(x => x.purchased_at >= fromUtc);
            }

            if (toDate.HasValue)
            {
                var toUtc = toDate.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(toDate.Value, DateTimeKind.Utc)
                    : toDate.Value.ToUniversalTime();
                query = query.Where(x => x.purchased_at <= toUtc);
            }

            return query;
        }

        [HttpGet("purchases")]
        public async Task<IActionResult> GetPurchases(
            [FromQuery] string? search,
            [FromQuery] string? status,
            [FromQuery] string? gateway,
            [FromQuery] Guid? courseId,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 15)
        {
            var query = BuildUnifiedPurchasesQuery(search, status, gateway, courseId, fromDate, toDate);

            var totalPurchases = await query.CountAsync();
            var totalRevenue = await query
                .Where(x => x.status == "COMPLETED")
                .SumAsync(x => (long)x.course_price);

            var purchases = await query
                .OrderByDescending(p => p.purchased_at)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(new
            {
                success = true,
                total_count = totalPurchases,
                total_revenue = totalRevenue,
                page = page,
                page_size = pageSize,
                purchases = purchases
            });
        }

        [HttpGet("purchases/export")]
        public async Task<IActionResult> ExportPurchases(
            [FromQuery] string? search,
            [FromQuery] string? status,
            [FromQuery] string? gateway,
            [FromQuery] Guid? courseId,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate)
        {
            var query = BuildUnifiedPurchasesQuery(search, status, gateway, courseId, fromDate, toDate);

            var list = await query
                .OrderByDescending(p => p.purchased_at)
                .Take(5000)
                .ToListAsync();

            var csvBuilder = new System.Text.StringBuilder();
            // UTF-8 BOM for Persian Excel compatibility
            csvBuilder.Append('\uFEFF');
            csvBuilder.AppendLine("شناسه خرید,نام کاربر,شماره همراه,دوره,مبلغ (تومان),درگاه پرداخت,شناسه تراکنش,وضعیت,تاریخ خرید");

            foreach (var item in list)
            {
                var cleanCourse = (item.course_title ?? "").Replace("\"", "\"\"");
                var cleanUser = (item.username ?? "").Replace("\"", "\"\"");
                var mobile = item.mobile_number ?? "";
                var provider = item.payment_provider ?? "";
                var txId = item.transaction_id ?? "";
                var stat = item.status ?? "";
                csvBuilder.AppendLine($"\"{item.purchase_id}\",\"{cleanUser}\",\"{mobile}\",\"{cleanCourse}\",{item.course_price},\"{provider}\",\"{txId}\",\"{stat}\",\"{item.purchased_at:yyyy-MM-dd HH:mm:ss}\"");
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes(csvBuilder.ToString());
            var fileName = $"purchases_export_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv";
            return File(bytes, "text/csv; charset=utf-8", fileName);
        }

        [HttpPatch("users/{userId}/courses/{courseId}")]
        public async Task<IActionResult> ToggleCourseAccess(Guid userId, Guid courseId, [FromBody] ToggleCourseAccessInput input)
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User not found." });
            }

            var course = await _context.Courses.FindAsync(courseId);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            var purchase = await _context.Purchases.FirstOrDefaultAsync(p => p.UserId == userId && p.CourseId == courseId);
            string? beforeJson = purchase != null ? JsonSerializer.Serialize(new
            {
                purchase.Id,
                purchase.UserId,
                purchase.CourseId,
                purchase.Status,
                purchase.PaymentProvider,
                purchase.TransactionId,
                purchase.PurchasedAt
            }) : null;
            string? afterJson = null;

            if (input.GrantAccess)
            {
                if (purchase == null)
                {
                    purchase = new Purchase
                    {
                        Id = Guid.NewGuid(),
                        UserId = userId,
                        CourseId = courseId,
                        PaymentProvider = "ADMIN_GRANT",
                        TransactionId = $"MANUAL_{Guid.NewGuid().ToString("N").Substring(0, 10).ToUpper()}",
                        Status = "COMPLETED",
                        PurchasedAt = DateTime.UtcNow
                    };
                    await _context.Purchases.AddAsync(purchase);
                }
                else
                {
                    purchase.Status = "COMPLETED";
                    if (purchase.PaymentProvider != "ZARINPAL" && purchase.PaymentProvider != "CAFE_BAZAAR")
                    {
                        purchase.PaymentProvider = "ADMIN_GRANT";
                    }
                    _context.Entry(purchase).State = EntityState.Modified;
                }

                await _context.SaveChangesAsync();
                afterJson = JsonSerializer.Serialize(new
                {
                    purchase = new
                    {
                        purchase.Id,
                        purchase.UserId,
                        purchase.CourseId,
                        purchase.Status,
                        purchase.PaymentProvider,
                        purchase.TransactionId,
                        purchase.PurchasedAt
                    },
                    reason = input.Reason,
                    granted_by = GetAdminUsername(),
                    granted_at = DateTime.UtcNow
                });

                // Publish Event Bus payload (triggers S3 backup replication)
                await _eventBus.PublishAsync(new PurchaseCompletedEvent(purchase));

                await _auditLogService.LogActionAsync(
                    GetAdminUsername(),
                    "GRANT_COURSE_ACCESS",
                    $"User:{userId}|Course:{courseId}",
                    beforeJson,
                    afterJson
                );
            }
            else
            {
                if (purchase != null)
                {
                    purchase.Status = "REFUNDED";
                    _context.Entry(purchase).State = EntityState.Modified;
                    await _context.SaveChangesAsync();
                    afterJson = JsonSerializer.Serialize(new
                    {
                        purchase = new
                        {
                            purchase.Id,
                            purchase.UserId,
                            purchase.CourseId,
                            purchase.Status,
                            purchase.PaymentProvider,
                            purchase.TransactionId,
                            purchase.PurchasedAt
                        },
                        reason = input.Reason,
                        revoked_by = GetAdminUsername(),
                        revoked_at = DateTime.UtcNow
                    });

                    await _auditLogService.LogActionAsync(
                        GetAdminUsername(),
                        "REVOKE_COURSE_ACCESS",
                        $"User:{userId}|Course:{courseId}",
                        beforeJson,
                        afterJson
                    );
                }
            }

            return Ok(new { success = true, message = "Course access state toggled successfully." });
        }

        [HttpPatch("users/{userId}/packages/{packageId}")]
        public async Task<IActionResult> TogglePackageAccess(Guid userId, Guid packageId, [FromBody] ToggleCourseAccessInput input)
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User not found." });
            }

            var package = await _context.CoursePackages
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.Id == packageId);

            if (package == null)
            {
                return NotFound(new { success = false, message = "Course package not found." });
            }

            var pkgPurchase = await _context.PackagePurchases
                .FirstOrDefaultAsync(p => p.UserId == userId && p.PackageId == packageId);

            string? beforeJson = pkgPurchase != null ? JsonSerializer.Serialize(new
            {
                pkgPurchase.Id,
                pkgPurchase.UserId,
                pkgPurchase.PackageId,
                pkgPurchase.AmountPaid,
                pkgPurchase.Status,
                pkgPurchase.PaymentProvider,
                pkgPurchase.TransactionId,
                pkgPurchase.PurchasedAt
            }) : null;
            string? afterJson = null;

            if (input.GrantAccess)
            {
                if (pkgPurchase == null)
                {
                    pkgPurchase = new PackagePurchase
                    {
                        Id = Guid.NewGuid(),
                        UserId = userId,
                        PackageId = packageId,
                        AmountPaid = 0,
                        PaymentProvider = "ADMIN_GRANT",
                        TransactionId = $"MANUAL_PKG_{Guid.NewGuid().ToString("N").Substring(0, 10).ToUpper()}",
                        Status = "COMPLETED",
                        PurchasedAt = DateTime.UtcNow
                    };
                    await _context.PackagePurchases.AddAsync(pkgPurchase);
                }
                else
                {
                    pkgPurchase.Status = "COMPLETED";
                    pkgPurchase.PurchasedAt = DateTime.UtcNow;
                    _context.Entry(pkgPurchase).State = EntityState.Modified;
                }

                // Grant access to all constituent courses in package
                if (package.Items != null && package.Items.Count > 0)
                {
                    foreach (var item in package.Items)
                    {
                        var cPurchase = await _context.Purchases
                            .FirstOrDefaultAsync(p => p.UserId == userId && p.CourseId == item.CourseId);

                        if (cPurchase == null)
                        {
                            cPurchase = new Purchase
                            {
                                Id = Guid.NewGuid(),
                                UserId = userId,
                                CourseId = item.CourseId,
                                PaymentProvider = "ADMIN_GRANT_BUNDLE",
                                TransactionId = $"MANUAL_PKG_{pkgPurchase.Id.ToString("N").Substring(0, 8)}_{item.CourseId.ToString("N").Substring(0, 6)}",
                                Status = "COMPLETED",
                                PurchasedAt = DateTime.UtcNow
                            };
                            await _context.Purchases.AddAsync(cPurchase);
                        }
                        else
                        {
                            cPurchase.Status = "COMPLETED";
                            _context.Entry(cPurchase).State = EntityState.Modified;
                        }

                        await _eventBus.PublishAsync(new PurchaseCompletedEvent(cPurchase));
                    }
                }

                await _context.SaveChangesAsync();
                afterJson = JsonSerializer.Serialize(new
                {
                    packagePurchase = new
                    {
                        pkgPurchase.Id,
                        pkgPurchase.UserId,
                        pkgPurchase.PackageId,
                        pkgPurchase.AmountPaid,
                        pkgPurchase.Status,
                        pkgPurchase.PaymentProvider,
                        pkgPurchase.TransactionId,
                        pkgPurchase.PurchasedAt
                    },
                    reason = input.Reason,
                    granted_by = GetAdminUsername(),
                    granted_at = DateTime.UtcNow
                });

                await _auditLogService.LogActionAsync(
                    GetAdminUsername(),
                    "GRANT_PACKAGE_ACCESS",
                    $"User:{userId}|Package:{packageId}",
                    beforeJson,
                    afterJson
                );
            }
            else
            {
                if (pkgPurchase != null)
                {
                    pkgPurchase.Status = "REFUNDED";
                    _context.Entry(pkgPurchase).State = EntityState.Modified;
                }

                // Revoke constituent courses
                if (package.Items != null && package.Items.Count > 0)
                {
                    foreach (var item in package.Items)
                    {
                        var cPurchase = await _context.Purchases
                            .FirstOrDefaultAsync(p => p.UserId == userId && p.CourseId == item.CourseId);
                        if (cPurchase != null && cPurchase.Status == "COMPLETED")
                        {
                            cPurchase.Status = "REFUNDED";
                            _context.Entry(cPurchase).State = EntityState.Modified;
                        }
                    }
                }

                await _context.SaveChangesAsync();
                afterJson = JsonSerializer.Serialize(new
                {
                    packagePurchase = pkgPurchase != null ? new
                    {
                        pkgPurchase.Id,
                        pkgPurchase.UserId,
                        pkgPurchase.PackageId,
                        pkgPurchase.AmountPaid,
                        pkgPurchase.Status,
                        pkgPurchase.PaymentProvider,
                        pkgPurchase.TransactionId,
                        pkgPurchase.PurchasedAt
                    } : null,
                    reason = input.Reason,
                    revoked_by = GetAdminUsername(),
                    revoked_at = DateTime.UtcNow
                });

                await _auditLogService.LogActionAsync(
                    GetAdminUsername(),
                    "REVOKE_PACKAGE_ACCESS",
                    $"User:{userId}|Package:{packageId}",
                    beforeJson,
                    afterJson
                );
            }

            return Ok(new { success = true, message = "Package access state toggled successfully." });
        }

        [HttpPost("users/{userId:guid}/wipe-purchases")]
        public async Task<IActionResult> WipeUserPurchases(Guid userId, [FromBody] WipeUserPurchasesInput input)
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User not found." });
            }

            var reason = string.IsNullOrWhiteSpace(input.Reason)
                ? "Admin wiped all user purchases."
                : input.Reason.Trim();

            // Find all active course purchases
            var activePurchases = await _context.Purchases
                .Include(p => p.Course)
                .Where(p => p.UserId == userId && (p.Status == "COMPLETED" || p.Status == "PENDING"))
                .ToListAsync();

            // Find all active package purchases
            var activePackagePurchases = await _context.PackagePurchases
                .Include(p => p.Package)
                .Where(p => p.UserId == userId && (p.Status == "COMPLETED" || p.Status == "PENDING"))
                .ToListAsync();

            if (activePurchases.Count == 0 && activePackagePurchases.Count == 0)
            {
                return Ok(new
                {
                    success = true,
                    message = "No active course or package purchases found for this user.",
                    wiped_courses_count = 0,
                    wiped_packages_count = 0
                });
            }

            var beforeState = new
            {
                user_id = userId,
                active_courses = activePurchases.Select(p => new { p.Id, p.CourseId, CourseTitle = p.Course?.Title, p.Status, p.PaymentProvider, p.PurchasedAt }),
                active_packages = activePackagePurchases.Select(p => new { p.Id, p.PackageId, PackageTitle = p.Package?.Title, p.Status, p.PaymentProvider, p.PurchasedAt })
            };

            foreach (var p in activePurchases)
            {
                p.Status = "REFUNDED";
                _context.Entry(p).State = EntityState.Modified;
            }

            foreach (var pkg in activePackagePurchases)
            {
                pkg.Status = "REFUNDED";
                _context.Entry(pkg).State = EntityState.Modified;
            }

            await _context.SaveChangesAsync();

            var afterState = new
            {
                user_id = userId,
                reason = reason,
                wiped_by = GetAdminUsername(),
                wiped_at = DateTime.UtcNow,
                wiped_courses_count = activePurchases.Count,
                wiped_packages_count = activePackagePurchases.Count
            };

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "WIPE_USER_PURCHASES",
                $"User:{userId}",
                JsonSerializer.Serialize(beforeState),
                JsonSerializer.Serialize(afterState)
            );

            return Ok(new
            {
                success = true,
                message = $"Successfully wiped {activePurchases.Count} active courses and {activePackagePurchases.Count} packages for this user.",
                wiped_courses_count = activePurchases.Count,
                wiped_packages_count = activePackagePurchases.Count
            });
        }

        [HttpPost("grants/quick")]
        public async Task<IActionResult> QuickGrantAccess([FromBody] QuickGrantInput input)
        {
            if (string.IsNullOrWhiteSpace(input.MobileNumber))
            {
                return BadRequest(new { success = false, message = "Mobile number is required." });
            }

            var cleanMobile = input.MobileNumber.Trim();
            var user = await _context.Users.FirstOrDefaultAsync(u => u.MobileNumber == cleanMobile);
            if (user == null)
            {
                return NotFound(new { success = false, message = $"User with mobile number '{cleanMobile}' was not found in the system." });
            }

            if (input.CourseId.HasValue && input.CourseId.Value != Guid.Empty)
            {
                var course = await _context.Courses.FindAsync(input.CourseId.Value);
                if (course == null)
                {
                    return NotFound(new { success = false, message = "Selected course not found." });
                }

                await ToggleCourseAccess(user.Id, course.Id, new ToggleCourseAccessInput
                {
                    GrantAccess = true,
                    Reason = input.Reason ?? "Direct admin quick-grant"
                });

                return Ok(new
                {
                    success = true,
                    message = $"Successfully granted course '{course.Title}' to user '{user.Username}' ({user.MobileNumber}).",
                    user = new { user.Id, user.Username, user.MobileNumber },
                    item = new { type = "COURSE", id = course.Id, title = course.Title }
                });
            }
            else if (input.PackageId.HasValue && input.PackageId.Value != Guid.Empty)
            {
                var package = await _context.CoursePackages.FindAsync(input.PackageId.Value);
                if (package == null)
                {
                    return NotFound(new { success = false, message = "Selected package not found." });
                }

                await TogglePackageAccess(user.Id, package.Id, new ToggleCourseAccessInput
                {
                    GrantAccess = true,
                    Reason = input.Reason ?? "Direct admin quick-grant"
                });

                return Ok(new
                {
                    success = true,
                    message = $"Successfully granted package '{package.Title}' to user '{user.Username}' ({user.MobileNumber}).",
                    user = new { user.Id, user.Username, user.MobileNumber },
                    item = new { type = "PACKAGE", id = package.Id, title = package.Title }
                });
            }

            return BadRequest(new { success = false, message = "Either CourseId or PackageId must be specified." });
        }

        #endregion

        #region Flashcard Typo Reports

        [HttpGet("reports")]
        public async Task<IActionResult> GetReports([FromQuery] string? status)
        {
            var query = _context.FlashcardReports.AsQueryable();

            if (!string.IsNullOrEmpty(status))
            {
                query = query.Where(r => r.Status == status);
            }

            var reports = await query
                .Join(_context.Users, r => r.UserId, u => u.Id, (r, u) => new { r, u })
                .Join(_context.Courses, ru => ru.r.CourseId, c => c.Id, (ru, c) => new
                {
                    report_id = ru.r.Id,
                    user_id = ru.u.Id,
                    username = ru.u.Username,
                    mobile_number = ru.u.MobileNumber,
                    course_id = c.Id,
                    course_title = c.Title,
                    card_number = ru.r.CardNumber,
                    report_text = ru.r.ReportText,
                    submitted_at = ru.r.SubmittedAt,
                    status = ru.r.Status
                })
                .OrderByDescending(r => r.submitted_at)
                .ToListAsync();

            return Ok(reports);
        }

        [HttpPatch("reports/{id}")]
        public async Task<IActionResult> UpdateReportStatus(Guid id, [FromBody] UpdateReportStatusInput input)
        {
            var report = await _context.FlashcardReports.FindAsync(id);
            if (report == null)
            {
                return NotFound(new { success = false, message = "Report not found." });
            }

            var beforeJson = JsonSerializer.Serialize(report);
            report.Status = input.Status ?? report.Status;

            _context.Entry(report).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(report);
            await _auditLogService.LogActionAsync(GetAdminUsername(), "UPDATE_REPORT", $"Report:{id}", beforeJson, afterJson);

            return Ok(new { success = true, message = "Report status updated successfully.", report });
        }

        #endregion

        #region Announcements CRUD

        [HttpGet("announcements")]
        public async Task<IActionResult> GetAnnouncements()
        {
            var list = await _context.Announcements.OrderByDescending(a => a.PublishedAt).ToListAsync();
            return Ok(list);
        }

        [HttpPost("announcements")]
        public async Task<IActionResult> CreateAnnouncement([FromBody] AnnouncementInput input)
        {
            var announcement = new Announcement
            {
                Id = Guid.NewGuid(),
                Title = input.Title,
                Content = input.Content,
                PublishedAt = DateTime.UtcNow
            };

            await _context.Announcements.AddAsync(announcement);
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(announcement);
            await _auditLogService.LogActionAsync(GetAdminUsername(), "CREATE_ANNOUNCEMENT", $"Announcement:{announcement.Id}", null, afterJson);

            return Ok(new { success = true, announcement });
        }

        [HttpPut("announcements/{id}")]
        public async Task<IActionResult> UpdateAnnouncement(Guid id, [FromBody] AnnouncementInput input)
        {
            var announcement = await _context.Announcements.FindAsync(id);
            if (announcement == null)
            {
                return NotFound(new { success = false, message = "Announcement not found." });
            }

            var beforeJson = JsonSerializer.Serialize(announcement);
            announcement.Title = input.Title;
            announcement.Content = input.Content;

            _context.Entry(announcement).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(announcement);
            await _auditLogService.LogActionAsync(GetAdminUsername(), "UPDATE_ANNOUNCEMENT", $"Announcement:{id}", beforeJson, afterJson);

            return Ok(new { success = true, announcement });
        }

        [HttpDelete("announcements/{id}")]
        public async Task<IActionResult> DeleteAnnouncement(Guid id)
        {
            var announcement = await _context.Announcements.FindAsync(id);
            if (announcement == null)
            {
                return NotFound(new { success = false, message = "Announcement not found." });
            }

            var beforeJson = JsonSerializer.Serialize(announcement);
            _context.Announcements.Remove(announcement);
            await _context.SaveChangesAsync();

            await _auditLogService.LogActionAsync(GetAdminUsername(), "DELETE_ANNOUNCEMENT", $"Announcement:{id}", beforeJson, null);

            return Ok(new { success = true, message = "Announcement deleted successfully." });
        }

        #endregion

        #region Banners CRUD

        [HttpGet("banners")]
        public async Task<IActionResult> GetBanners()
        {
            var list = await _context.Banners.OrderBy(b => b.DisplayOrder).ToListAsync();
            return Ok(list);
        }

        [HttpPost("banners")]
        public async Task<IActionResult> CreateBanner([FromBody] BannerInput input)
        {
            var banner = new Banner
            {
                Id = Guid.NewGuid(),
                ImageUrl = input.ImageUrl,
                LinkUrl = input.LinkUrl,
                DisplayOrder = input.DisplayOrder,
                IsActive = input.IsActive ?? true
            };

            await _context.Banners.AddAsync(banner);
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(banner);
            await _auditLogService.LogActionAsync(GetAdminUsername(), "CREATE_BANNER", $"Banner:{banner.Id}", null, afterJson);

            return Ok(new { success = true, banner });
        }

        [HttpPut("banners/{id}")]
        public async Task<IActionResult> UpdateBanner(Guid id, [FromBody] BannerInput input)
        {
            var banner = await _context.Banners.FindAsync(id);
            if (banner == null)
            {
                return NotFound(new { success = false, message = "Banner not found." });
            }

            var beforeJson = JsonSerializer.Serialize(banner);
            var previousImageUrl = banner.ImageUrl;
            banner.ImageUrl = input.ImageUrl;
            banner.LinkUrl = input.LinkUrl;
            banner.DisplayOrder = input.DisplayOrder;
            banner.IsActive = input.IsActive ?? banner.IsActive;

            _context.Entry(banner).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            if (!string.Equals(previousImageUrl, banner.ImageUrl, StringComparison.OrdinalIgnoreCase))
            {
                await TryDeleteOrphanedUploadFileAsync(previousImageUrl);
            }

            var afterJson = JsonSerializer.Serialize(banner);
            await _auditLogService.LogActionAsync(GetAdminUsername(), "UPDATE_BANNER", $"Banner:{id}", beforeJson, afterJson);

            return Ok(new { success = true, banner });
        }

        [HttpDelete("banners/{id}")]
        public async Task<IActionResult> DeleteBanner(Guid id)
        {
            var banner = await _context.Banners.FindAsync(id);
            if (banner == null)
            {
                return NotFound(new { success = false, message = "Banner not found." });
            }

            var beforeJson = JsonSerializer.Serialize(banner);
            var previousImageUrl = banner.ImageUrl;
            _context.Banners.Remove(banner);
            await _context.SaveChangesAsync();

            await TryDeleteOrphanedUploadFileAsync(previousImageUrl);

            await _auditLogService.LogActionAsync(GetAdminUsername(), "DELETE_BANNER", $"Banner:{id}", beforeJson, null);

            return Ok(new { success = true, message = "Banner deleted successfully." });
        }

        #endregion

        #region Audit Logs View

        [HttpGet("audit-logs")]
        public async Task<IActionResult> GetAuditLogs([FromQuery] int page = 1, [FromQuery] int pageSize = 30)
        {
            var query = _context.AuditLogs.AsQueryable();
            var totalLogs = await query.CountAsync();
            var logs = await query
                .OrderByDescending(l => l.Timestamp)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(new
            {
                success = true,
                total_count = totalLogs,
                page = page,
                page_size = pageSize,
                logs = logs
            });
        }

        #endregion

        #region Course Management CRUD

        [HttpGet("courses")]
        public async Task<IActionResult> GetCourses([FromQuery] string? search, [FromQuery] bool includeArchived = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 15)
        {
            var query = _context.Courses.AsQueryable();

            if (!includeArchived)
            {
                query = query.Where(c => !c.IsArchived);
            }

            if (!string.IsNullOrEmpty(search))
            {
                var cleanSearch = search.Trim().ToLower();
                query = query.Where(c => c.Title.ToLower().Contains(cleanSearch) || 
                                         (c.Category != null && c.Category.ToLower().Contains(cleanSearch)));
            }

            var totalCourses = await query.CountAsync();
            var courses = await query
                .OrderByDescending(c => c.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(new
            {
                success = true,
                total_count = totalCourses,
                page = page,
                page_size = pageSize,
                courses = courses
            });
        }

        [HttpGet("courses/{id}")]
        public async Task<IActionResult> GetCourseById(Guid id)
        {
            var course = await _context.Courses.FindAsync(id);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            return Ok(new { success = true, course });
        }

        [HttpPost("courses/upload")]
        [RequestSizeLimit(100_000_000)] // 100MB max limit
        public async Task<IActionResult> UploadCoursePackage([FromForm] IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, message = "No file uploaded." });
            }

            if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { success = false, message = "File must be a ZIP archive." });
            }

            var tempZipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.zip");

            try
            {
                using (var stream = new FileStream(tempZipPath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                return await ProcessZipPackageInternal(tempZipPath, file.FileName);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"Failed to save uploaded file: {ex.Message}" });
            }
        }

        [HttpPost("courses/upload-chunk")]
        [RequestSizeLimit(20_000_000)] // 20MB chunk max limit
        public async Task<IActionResult> UploadCourseChunk(
            IFormFile file,
            [FromForm(Name = "uploadId")] string uploadId,
            [FromForm(Name = "chunkIndex")] int chunkIndex,
            [FromForm(Name = "totalChunks")] int totalChunks,
            [FromForm(Name = "fileName")] string fileName)
        {
            // Bind fields individually (not via a complex DTO). Complex [FromForm] DTOs that
            // also contain IFormFile have been observed to leave int fields at their defaults
            // (ChunkIndex=0), which made every chunk overwrite chunk_00000.tmp and left the
            // admin UI stuck at ~20% for multi-chunk packages such as 1100.zip.
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, message = "Chunk file is empty." });
            }

            if (string.IsNullOrEmpty(uploadId))
            {
                return BadRequest(new { success = false, message = "UploadId is required." });
            }

            if (totalChunks <= 0 || chunkIndex < 0 || chunkIndex >= totalChunks)
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"Invalid chunk metadata (chunkIndex={chunkIndex}, totalChunks={totalChunks})."
                });
            }

            var chunkDir = Path.Combine(Path.GetTempPath(), "chunks", uploadId);
            if (!Directory.Exists(chunkDir))
            {
                Directory.CreateDirectory(chunkDir);
            }

            var chunkFilePath = Path.Combine(chunkDir, $"chunk_{chunkIndex:D5}.tmp");
            using (var stream = new FileStream(chunkFilePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            _logger.LogInformation(
                "Received course upload chunk {ChunkIndex}/{TotalChunks} for upload {UploadId} ({Bytes} bytes)",
                chunkIndex + 1, totalChunks, uploadId, file.Length);

            var uploadedChunks = Directory.GetFiles(chunkDir, "chunk_*.tmp");
            var distinctIndices = uploadedChunks
                .Select(p => Path.GetFileNameWithoutExtension(p))
                .Where(n => n.StartsWith("chunk_"))
                .Select(n => int.TryParse(n.Substring(6), out int idx) ? idx : -1)
                .Where(idx => idx >= 0 && idx < totalChunks)
                .ToHashSet();

            if (distinctIndices.Count < totalChunks)
            {
                if (chunkIndex == totalChunks - 1)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Final chunk received, but only {distinctIndices.Count}/{totalChunks} distinct chunks exist on server for upload {uploadId}."
                    });
                }
                return Ok(new { success = true, message = $"Chunk {chunkIndex + 1}/{totalChunks} received.", completed = false });
            }

            // Reassemble chunks into single ZIP file (ordered by padded index in the filename).
            Array.Sort(uploadedChunks, StringComparer.Ordinal);
            var tempZipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.zip");
            try
            {
                using (var destinationStream = new FileStream(tempZipPath, FileMode.Create))
                {
                    foreach (var chunkPath in uploadedChunks)
                    {
                        using (var sourceStream = new FileStream(chunkPath, FileMode.Open, FileAccess.Read))
                        {
                            await sourceStream.CopyToAsync(destinationStream);
                        }
                    }
                }

                return await ProcessZipPackageInternal(tempZipPath, fileName);
            }
            finally
            {
                try { Directory.Delete(chunkDir, true); } catch { }
            }
        }

        private async Task<IActionResult> ProcessZipPackageInternal(string tempZipPath, string originalFileName)
        {
            var tempExtractDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

            try
            {
                // Extract ZIP
                System.IO.Compression.ZipFile.ExtractToDirectory(tempZipPath, tempExtractDir);

                // 1. Find manifest.json and SQLite database file (*.db) recursively
                var manifestFiles = Directory.GetFiles(tempExtractDir, "manifest.json", SearchOption.AllDirectories);
                var manifestPath = manifestFiles.Length > 0 ? manifestFiles[0] : null;

                var dbFiles = Directory.GetFiles(tempExtractDir, "*.db", SearchOption.AllDirectories);
                if (dbFiles.Length == 0)
                {
                    return BadRequest(new { success = false, message = "No SQLite database (.db) file found in the uploaded package." });
                }
                var dbPath = dbFiles[0];

                Guid courseId;
                string title;
                string? description = null;
                string? category = null;
                string? difficulty = null;
                decimal price = 0;
                int version = 1;
                int cardCount = 0;
                string? checksum = null;

                bool isPublished = true;
                bool isCriticalUpdate = false;
                string? allowedPlatforms = null;
                int minBuildNumber = 0;

                if (manifestPath != null && System.IO.File.Exists(manifestPath))
                {
                    var manifestContent = await System.IO.File.ReadAllTextAsync(manifestPath);
                    using var doc = JsonDocument.Parse(manifestContent);
                    var root = doc.RootElement;

                    var courseIdStr = root.GetProperty("course_id").GetString();
                    if (!Guid.TryParse(courseIdStr, out courseId))
                    {
                        return BadRequest(new { success = false, message = "Invalid course_id in manifest.json." });
                    }

                    title = root.GetProperty("title").GetString() ?? "Untitled Course";
                    if (root.TryGetProperty("description", out var descProp)) description = descProp.GetString();
                    if (root.TryGetProperty("category", out var catProp)) category = catProp.GetString();
                    if (root.TryGetProperty("difficulty", out var diffProp)) difficulty = diffProp.GetString();
                    if (root.TryGetProperty("price", out var priceProp)) price = priceProp.GetDecimal();
                    if (root.TryGetProperty("version", out var versionProp)) version = versionProp.GetInt32();
                    if (root.TryGetProperty("card_count", out var countProp)) cardCount = countProp.GetInt32();
                    if (root.TryGetProperty("db_checksum_sha256", out var checkProp)) checksum = checkProp.GetString();
                    if (root.TryGetProperty("is_published", out var pubProp)) isPublished = pubProp.GetBoolean();
                    if (root.TryGetProperty("is_critical_update", out var criticalProp)) isCriticalUpdate = criticalProp.GetBoolean();
                    if (root.TryGetProperty("allowed_platforms", out var platformsProp)) allowedPlatforms = platformsProp.GetString();
                    if (root.TryGetProperty("min_build_number", out var minBuildProp)) minBuildNumber = minBuildProp.GetInt32();
                }
                else
                {
                    // Fallback metadata generation for packages without manifest.json (e.g. 1100.zip)
                    var fileNameNoExt = Path.GetFileNameWithoutExtension(originalFileName);
                    if (fileNameNoExt.Equals("1100", StringComparison.OrdinalIgnoreCase))
                    {
                        courseId = Guid.Parse("11000000-0000-0000-0000-000000001100");
                        title = "1100 Words You Need to Know";
                        description = "Master 1,100 essential English vocabulary words with sentences, Persian translations, and native audio pronunciations.";
                        category = "Vocabulary";
                        difficulty = "Intermediate";
                    }
                    else if (fileNameNoExt.Equals("504", StringComparison.OrdinalIgnoreCase))
                    {
                        courseId = Guid.Parse("50400000-0000-0000-0000-000000000504");
                        title = "504 Absolutely Essential Words";
                        description = "Master 504 essential English vocabulary words with sentences, Persian translations, and native audio pronunciations.";
                        category = "Vocabulary";
                        difficulty = "Intermediate";
                    }
                    else
                    {
                        courseId = Guid.NewGuid();
                        title = fileNameNoExt;
                        category = "General";
                        difficulty = "Intermediate";
                    }
                }

                // Note: the manifest's "db_checksum_sha256" (if present) describes the checksum of the
                // authored course.db, not of the distributable package. The checksum actually verified by
                // the mobile client is always computed below, from the exact ZIP bytes it will download.

                // 2. Read cards from SQLite database dynamically supporting various column naming conventions
                var cardsList = new System.Collections.Generic.List<Card>();
                using (var sqliteConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
                {
                    await sqliteConn.OpenAsync();

                    // Retrieve column schema
                    var columns = new System.Collections.Generic.List<string>();
                    using (var schemaCmd = new Microsoft.Data.Sqlite.SqliteCommand("PRAGMA table_info(cards)", sqliteConn))
                    using (var reader = await schemaCmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            columns.Add(reader.GetString(1).ToLowerInvariant());
                        }
                    }

                    var cleanColumns = columns.Select(c => c.Replace("_", "").Replace(" ", "").Replace("-", "")).ToList();
                    int FindCol(params string[] aliases)
                    {
                        foreach (var alias in aliases)
                        {
                            var clean = alias.ToLowerInvariant().Replace("_", "").Replace(" ", "").Replace("-", "");
                            int idx = cleanColumns.IndexOf(clean);
                            if (idx != -1) return idx;
                        }
                        return -1;
                    }

                    int idxCardNum = FindCol("cardnumber", "number", "id");
                    int idxQuestion = FindCol("questiontext", "questions", "question", "front");
                    int idxAnswer = FindCol("answertext", "answers", "answer", "back");
                    int idxImage = FindCol("imagename", "frontimage", "image", "imageurl");
                    int idxAudio = FindCol("audioname", "frontvoice", "audio", "audiourl");
                    int idxOptions = FindCol("options", "choices");

                    int idxOpt1 = FindCol("firstoption", "option1", "opt1", "choice1", "1stoption", "optiona", "opta", "choicea", "gozine1", "gozineh1", "oneoption", "1st", "opt_1", "opt_a");
                    int idxOpt2 = FindCol("secondoption", "option2", "opt2", "choice2", "2ndoption", "optionb", "optb", "choiceb", "gozine2", "gozineh2", "twooption", "2nd", "opt_2", "opt_b");
                    int idxOpt3 = FindCol("thirdoption", "option3", "opt3", "choice3", "3rdoption", "optionc", "optc", "choicec", "gozine3", "gozineh3", "threeoption", "3rd", "opt_3", "opt_c");
                    int idxOpt4 = FindCol("fourthoption", "forthoption", "option4", "opt4", "choice4", "4thoption", "fouroption", "optiond", "optd", "choiced", "gozine4", "gozineh4", "four", "4th", "opt_4", "opt_d");

                    using (var sqliteCmd = new Microsoft.Data.Sqlite.SqliteCommand("SELECT * FROM cards", sqliteConn))
                    using (var reader = await sqliteCmd.ExecuteReaderAsync())
                    {
                        int rowCounter = 1;
                        while (await reader.ReadAsync())
                        {
                            int cardNum = idxCardNum != -1 && !reader.IsDBNull(idxCardNum) ? Convert.ToInt32(reader.GetValue(idxCardNum)) : rowCounter;
                            string qText = idxQuestion != -1 && !reader.IsDBNull(idxQuestion) ? reader.GetString(idxQuestion) : "Question";
                            string aText = idxAnswer != -1 && !reader.IsDBNull(idxAnswer) ? reader.GetString(idxAnswer) : "Answer";
                            string? imgName = idxImage != -1 && !reader.IsDBNull(idxImage) ? reader.GetString(idxImage) : null;
                            string? audName = idxAudio != -1 && !reader.IsDBNull(idxAudio) ? reader.GetString(idxAudio) : null;

                            string? optionsJson = null;
                            if (idxOptions != -1 && !reader.IsDBNull(idxOptions))
                            {
                                string rawOpt = reader.GetString(idxOptions).Trim();
                                if (!string.IsNullOrEmpty(rawOpt))
                                {
                                    if (rawOpt.StartsWith("[") && rawOpt.EndsWith("]"))
                                    {
                                        optionsJson = rawOpt;
                                    }
                                    else
                                    {
                                        var parts = rawOpt.Split(new[] { '\n', ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                                                          .Select(p => p.Trim())
                                                          .Where(p => !string.IsNullOrEmpty(p) && !string.Equals(p, "null", StringComparison.OrdinalIgnoreCase))
                                                          .ToList();
                                        if (parts.Count > 0)
                                        {
                                            optionsJson = JsonSerializer.Serialize(parts);
                                        }
                                    }
                                }
                            }

                            if (string.IsNullOrEmpty(optionsJson))
                            {
                                var separateOpts = new System.Collections.Generic.List<string>();
                                foreach (var optIdx in new[] { idxOpt1, idxOpt2, idxOpt3, idxOpt4 })
                                {
                                    if (optIdx != -1 && !reader.IsDBNull(optIdx))
                                    {
                                        string optVal = reader.GetString(optIdx).Trim();
                                        if (!string.IsNullOrEmpty(optVal) && !string.Equals(optVal, "null", StringComparison.OrdinalIgnoreCase) && !string.Equals(optVal, "none", StringComparison.OrdinalIgnoreCase))
                                        {
                                            separateOpts.Add(optVal);
                                        }
                                    }
                                }
                                if (separateOpts.Count > 0)
                                {
                                    optionsJson = JsonSerializer.Serialize(separateOpts);
                                }
                            }

                            cardsList.Add(new Card
                            {
                                Id = Guid.NewGuid(),
                                CourseId = courseId,
                                CardNumber = cardNum,
                                QuestionText = qText,
                                AnswerText = aText,
                                ImageUrl = imgName,
                                AudioUrl = audName,
                                Options = optionsJson
                            });
                            rowCounter++;
                        }
                    }
                }

                if (cardsList.Count != cardCount)
                {
                    cardCount = cardsList.Count;
                }

                // 3. Build a mobile-compatible package and save it to wwwroot/courses/{course_id}.zip.
                // We never store the raw uploaded ZIP verbatim: legacy/author packages (e.g. 504.zip) nest
                // the .db file inside a subfolder, use non-standard column names, and keep media in
                // arbitrarily named folders (e.g. "pronunciation/"). The mobile client strictly requires a
                // root-level "course.db" (matching docs/course/course_db_specification.md) plus flattened
                // "images/"/"audio/" folders, or it fails to process the download entirely.
                var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var coursesDir = Path.Combine(wwwrootPath, "courses");
                var relativeDownloadUrl = $"/courses/{courseId}.zip";
                var builtZipPath = await BuildCompliantCoursePackageZipAsync(
                    tempExtractDir, courseId, title, description, category, difficulty, price, version, cardsList);

                try
                {
                    if (!Directory.Exists(coursesDir))
                    {
                        Directory.CreateDirectory(coursesDir);
                    }

                    var targetZipPath = Path.Combine(coursesDir, $"{courseId}.zip");
                    if (System.IO.File.Exists(targetZipPath))
                    {
                        System.IO.File.Delete(targetZipPath);
                    }
                    System.IO.File.Copy(builtZipPath, targetZipPath);

                    // The checksum returned to clients must match the exact bytes they will download & hash.
                    using var sha256 = System.Security.Cryptography.SHA256.Create();
                    using var checksumStream = System.IO.File.OpenRead(targetZipPath);
                    var hashBytes = await sha256.ComputeHashAsync(checksumStream);
                    checksum = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not save built course package to wwwroot/courses: {Message}", ex.Message);
                    try { if (System.IO.File.Exists(builtZipPath)) System.IO.File.Delete(builtZipPath); } catch { }
                    return StatusCode(500, new
                    {
                        success = false,
                        message = $"Course metadata was parsed, but the mobile package could not be saved to disk: {ex.Message}"
                    });
                }
                finally
                {
                    try { if (System.IO.File.Exists(builtZipPath)) System.IO.File.Delete(builtZipPath); } catch { }
                }

                // 4. Update or Insert in PostgreSQL
                using (var transaction = await _context.Database.BeginTransactionAsync())
                {
                    try
                    {
                        var existingCourse = await _context.Courses.FindAsync(courseId);
                        string? beforeJson = existingCourse != null ? JsonSerializer.Serialize(existingCourse) : null;

                        if (existingCourse != null)
                        {
                            existingCourse.Title = title;
                            existingCourse.Description = description;
                            existingCourse.Category = category;
                            existingCourse.Difficulty = difficulty;
                            existingCourse.Price = price;
                            existingCourse.Version = version;
                            existingCourse.ChecksumSha256 = checksum;
                            existingCourse.DownloadUrl = relativeDownloadUrl;
                            existingCourse.CardCount = cardCount;
                            existingCourse.IsPublished = isPublished;
                            existingCourse.IsCriticalUpdate = isCriticalUpdate;
                            existingCourse.UpdatedAt = DateTime.UtcNow;
                            if (!string.IsNullOrWhiteSpace(allowedPlatforms))
                            {
                                existingCourse.AllowedPlatforms = allowedPlatforms.Trim();
                            }
                            if (minBuildNumber > 0 || (manifestPath != null && System.IO.File.Exists(manifestPath)))
                            {
                                existingCourse.MinBuildNumber = minBuildNumber;
                            }
                            // Re-uploading a package is an explicit admin action to bring the
                            // course back into circulation, so reverse any prior archive state.
                            existingCourse.IsArchived = false;
                            existingCourse.ArchivedAt = null;

                            _context.Entry(existingCourse).State = EntityState.Modified;

                            // Remove existing cards
                            var oldCards = _context.Cards.Where(c => c.CourseId == courseId);
                            _context.Cards.RemoveRange(oldCards);
                            
                            // Insert new cards
                            await _context.Cards.AddRangeAsync(cardsList);
                            await _context.SaveChangesAsync();

                            var afterJson = JsonSerializer.Serialize(existingCourse);
                            await _auditLogService.LogActionAsync(
                                GetAdminUsername(),
                                "UPDATE_COURSE",
                                $"Course:{courseId}",
                                beforeJson,
                                afterJson
                            );
                        }
                        else
                        {
                            var newCourse = new Course
                            {
                                Id = courseId,
                                Title = title,
                                Description = description,
                                Category = category,
                                Difficulty = difficulty,
                                Price = price,
                                IsPublished = isPublished,
                                Version = version,
                                ChecksumSha256 = checksum,
                                DownloadUrl = relativeDownloadUrl,
                                CardCount = cardCount,
                                IsCriticalUpdate = isCriticalUpdate,
                                AllowedPlatforms = !string.IsNullOrWhiteSpace(allowedPlatforms) ? allowedPlatforms.Trim() : "zarinpal,bazaar,myket,googleplay,ios",
                                MinBuildNumber = minBuildNumber,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            await _context.Courses.AddAsync(newCourse);
                            await _context.Cards.AddRangeAsync(cardsList);
                            await _context.SaveChangesAsync();

                            var afterJson = JsonSerializer.Serialize(newCourse);
                            await _auditLogService.LogActionAsync(
                                GetAdminUsername(),
                                "CREATE_COURSE",
                                $"Course:{courseId}",
                                null,
                                afterJson
                            );
                        }

                        await transaction.CommitAsync();
                    }
                    catch (Exception)
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }

                return Ok(new { success = true, message = "Course package uploaded and parsed successfully.", course_id = courseId, completed = true });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"Failed to process package. Error: {ex.Message}" });
            }
            finally
            {
                try
                {
                    if (System.IO.File.Exists(tempZipPath)) System.IO.File.Delete(tempZipPath);
                    if (Directory.Exists(tempExtractDir)) Directory.Delete(tempExtractDir, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// Builds a mobile-client-compatible course package from whatever layout the author uploaded.
        /// Produces a ZIP containing a root-level "course.db" (schema per
        /// docs/course/course_db_specification.md) plus flattened "images/" and "audio/" folders,
        /// regardless of how the source package nested its .db file or media assets.
        /// </summary>
        private async Task<string> BuildCompliantCoursePackageZipAsync(
            string sourceExtractDir,
            Guid courseId,
            string title,
            string? description,
            string? category,
            string? difficulty,
            decimal price,
            int version,
            System.Collections.Generic.List<Card> cardsList)
        {
            var buildDir = Path.Combine(Path.GetTempPath(), $"pkg_{Guid.NewGuid()}");
            var imagesDir = Path.Combine(buildDir, "images");
            var audioDir = Path.Combine(buildDir, "audio");
            Directory.CreateDirectory(imagesDir);
            Directory.CreateDirectory(audioDir);

            // Index every non-db, non-manifest file from the source package by filename so legacy
            // packages with nested/renamed media folders (e.g. "pronunciation/word.mp3") still resolve.
            var mediaIndex = Directory.GetFiles(sourceExtractDir, "*.*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetFileName(f).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                .GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var card in cardsList)
            {
                if (!string.IsNullOrEmpty(card.ImageUrl) && mediaIndex.TryGetValue(card.ImageUrl, out var imgSrc))
                {
                    var dest = Path.Combine(imagesDir, Path.GetFileName(card.ImageUrl));
                    if (!System.IO.File.Exists(dest)) System.IO.File.Copy(imgSrc, dest);
                }
                if (!string.IsNullOrEmpty(card.AudioUrl) && mediaIndex.TryGetValue(card.AudioUrl, out var audSrc))
                {
                    var dest = Path.Combine(audioDir, Path.GetFileName(card.AudioUrl));
                    if (!System.IO.File.Exists(dest)) System.IO.File.Copy(audSrc, dest);
                }
            }

            var dbPath = Path.Combine(buildDir, "course.db");
            if (System.IO.File.Exists(dbPath)) System.IO.File.Delete(dbPath);

            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();

                using (var schemaCmd = conn.CreateCommand())
                {
                    schemaCmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS course (
                            id TEXT PRIMARY KEY,
                            title TEXT NOT NULL,
                            description TEXT,
                            category TEXT,
                            difficulty TEXT,
                            price REAL NOT NULL DEFAULT 0.0,
                            version INTEGER NOT NULL DEFAULT 1,
                            created_at TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS cards (
                            id TEXT PRIMARY KEY,
                            course_id TEXT NOT NULL,
                            card_number INTEGER NOT NULL,
                            question_text TEXT NOT NULL,
                            answer_text TEXT NOT NULL,
                            image_name TEXT,
                            audio_name TEXT,
                            options TEXT
                        );
                        CREATE UNIQUE INDEX IF NOT EXISTS idx_cards_course_number ON cards (course_id, card_number);
                    ";
                    await schemaCmd.ExecuteNonQueryAsync();
                }

                using (var tx = conn.BeginTransaction())
                {
                    using (var courseCmd = conn.CreateCommand())
                    {
                        courseCmd.Transaction = tx;
                        courseCmd.CommandText = "INSERT INTO course (id, title, description, category, difficulty, price, version, created_at) " +
                                                 "VALUES ($id,$title,$description,$category,$difficulty,$price,$version,$createdAt)";
                        courseCmd.Parameters.AddWithValue("$id", courseId.ToString());
                        courseCmd.Parameters.AddWithValue("$title", title);
                        courseCmd.Parameters.AddWithValue("$description", (object?)description ?? DBNull.Value);
                        courseCmd.Parameters.AddWithValue("$category", (object?)category ?? DBNull.Value);
                        courseCmd.Parameters.AddWithValue("$difficulty", (object?)difficulty ?? DBNull.Value);
                        courseCmd.Parameters.AddWithValue("$price", price);
                        courseCmd.Parameters.AddWithValue("$version", version);
                        courseCmd.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("o"));
                        await courseCmd.ExecuteNonQueryAsync();
                    }

                    foreach (var card in cardsList)
                    {
                        using var cardCmd = conn.CreateCommand();
                        cardCmd.Transaction = tx;
                        cardCmd.CommandText = "INSERT INTO cards (id, course_id, card_number, question_text, answer_text, image_name, audio_name, options) " +
                                               "VALUES ($id,$courseId,$cardNumber,$question,$answer,$image,$audio,$options)";
                        cardCmd.Parameters.AddWithValue("$id", card.Id.ToString());
                        cardCmd.Parameters.AddWithValue("$courseId", courseId.ToString());
                        cardCmd.Parameters.AddWithValue("$cardNumber", card.CardNumber);
                        cardCmd.Parameters.AddWithValue("$question", card.QuestionText);
                        cardCmd.Parameters.AddWithValue("$answer", card.AnswerText);
                        cardCmd.Parameters.AddWithValue("$image", (object?)(card.ImageUrl != null ? Path.GetFileName(card.ImageUrl) : null) ?? DBNull.Value);
                        cardCmd.Parameters.AddWithValue("$audio", (object?)(card.AudioUrl != null ? Path.GetFileName(card.AudioUrl) : null) ?? DBNull.Value);
                        cardCmd.Parameters.AddWithValue("$options", (object?)card.Options ?? DBNull.Value);
                        await cardCmd.ExecuteNonQueryAsync();
                    }

                    await tx.CommitAsync();
                }
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            if (Directory.GetFiles(imagesDir).Length == 0) Directory.Delete(imagesDir, true);
            if (Directory.GetFiles(audioDir).Length == 0) Directory.Delete(audioDir, true);

            var outputZipPath = Path.Combine(Path.GetTempPath(), $"built_{courseId}_{Guid.NewGuid()}.zip");
            if (System.IO.File.Exists(outputZipPath)) System.IO.File.Delete(outputZipPath);
            System.IO.Compression.ZipFile.CreateFromDirectory(buildDir, outputZipPath, System.IO.Compression.CompressionLevel.Optimal, false);

            try { Directory.Delete(buildDir, true); } catch { }

            return outputZipPath;
        }

        [HttpPut("courses/{id}")]
        public async Task<IActionResult> UpdateCourse(Guid id, [FromBody] AdminCourseUpdateInput input)
        {
            var course = await _context.Courses.FindAsync(id);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            var beforeJson = JsonSerializer.Serialize(course);
            var previousImageUrl = course.ImageUrl;

            course.Title = input.Title ?? course.Title;
            course.Description = input.Description ?? course.Description;
            course.Category = input.Category ?? course.Category;
            course.Difficulty = input.Difficulty ?? course.Difficulty;
            if (input.Price.HasValue) course.Price = input.Price.Value;
            if (input.IsPublished.HasValue) course.IsPublished = input.IsPublished.Value;
            if (input.IsCriticalUpdate.HasValue) course.IsCriticalUpdate = input.IsCriticalUpdate.Value;
            if (input.ImageUrl != null) course.ImageUrl = string.IsNullOrWhiteSpace(input.ImageUrl) ? null : input.ImageUrl.Trim();
            if (input.AllowedPlatforms != null)
            {
                var trimmed = input.AllowedPlatforms.Trim();
                course.AllowedPlatforms = string.IsNullOrWhiteSpace(trimmed) ? "none" : trimmed;
            }
            if (input.MinBuildNumber.HasValue) course.MinBuildNumber = input.MinBuildNumber.Value;
            if (input.IsBundleOnly.HasValue) course.IsBundleOnly = input.IsBundleOnly.Value;
            course.UpdatedAt = DateTime.UtcNow;

            _context.Entry(course).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            if (!string.Equals(previousImageUrl, course.ImageUrl, StringComparison.OrdinalIgnoreCase))
            {
                await TryDeleteOrphanedUploadFileAsync(previousImageUrl);
            }

            var afterJson = JsonSerializer.Serialize(course);
            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "UPDATE_COURSE_METADATA",
                $"Course:{id}",
                beforeJson,
                afterJson
            );

            return Ok(new { success = true, message = "Course metadata updated successfully.", course });
        }

        /// <summary>
        /// Archives (soft-deletes) a course: hides it from the public catalog and the
        /// default admin course list, but keeps its row, cards, package file, and all
        /// existing purchases intact so users who already bought/downloaded it keep access.
        /// Use POST courses/{id}/unarchive to reverse, or DELETE courses/{id}/purge for a
        /// permanent, destructive removal.
        /// </summary>
        [HttpDelete("courses/{id}")]
        public async Task<IActionResult> DeleteCourse(Guid id)
        {
            var course = await _context.Courses.FindAsync(id);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            if (course.IsArchived)
            {
                return Ok(new { success = true, message = "Course is already archived." });
            }

            var beforeJson = JsonSerializer.Serialize(course);

            course.IsArchived = true;
            course.ArchivedAt = DateTime.UtcNow;
            course.IsPublished = false;
            course.UpdatedAt = DateTime.UtcNow;

            _context.Entry(course).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(course);
            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "ARCHIVE_COURSE",
                $"Course:{id}",
                beforeJson,
                afterJson
            );

            return Ok(new { success = true, message = "Course archived successfully. Existing buyers keep access; it is hidden from the store." });
        }

        /// <summary>
        /// Reverses an archive: re-hides no fields, but sets IsArchived = false. Admin must
        /// still explicitly re-publish via PUT courses/{id} (IsPublished) if desired.
        /// </summary>
        [HttpPost("courses/{id}/unarchive")]
        public async Task<IActionResult> UnarchiveCourse(Guid id)
        {
            var course = await _context.Courses.FindAsync(id);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            var beforeJson = JsonSerializer.Serialize(course);

            course.IsArchived = false;
            course.ArchivedAt = null;
            course.UpdatedAt = DateTime.UtcNow;

            _context.Entry(course).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            var afterJson = JsonSerializer.Serialize(course);
            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "UNARCHIVE_COURSE",
                $"Course:{id}",
                beforeJson,
                afterJson
            );

            return Ok(new { success = true, message = "Course unarchived successfully.", course });
        }

        /// <summary>
        /// Permanently and irreversibly deletes a course: removes the row (cascading to
        /// cards, purchases, progress, and reports), and deletes the package file from disk.
        /// Intended only for legal/compliance removals or cleaning up test data - NOT for
        /// routine "take this course down" workflows, which should use DELETE courses/{id}
        /// (archive) instead so paying customers don't lose access.
        /// </summary>
        [HttpDelete("courses/{id}/purge")]
        public async Task<IActionResult> PurgeCourse(Guid id)
        {
            var course = await _context.Courses.FindAsync(id);
            if (course == null)
            {
                return NotFound(new { success = false, message = "Course not found." });
            }

            var beforeJson = JsonSerializer.Serialize(course);

            try
            {
                var targetZipPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "courses", $"{id}.zip");
                if (System.IO.File.Exists(targetZipPath))
                {
                    System.IO.File.Delete(targetZipPath);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: Failed to delete physical course ZIP file. Error: {ex.Message}");
            }

            var previousImageUrl = course.ImageUrl;
            _context.Courses.Remove(course);
            await _context.SaveChangesAsync();

            await TryDeleteOrphanedUploadFileAsync(previousImageUrl);

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "PURGE_COURSE",
                $"Course:{id}",
                beforeJson,
                null
            );

            return Ok(new { success = true, message = "Course and all related cards, purchases, and progress permanently deleted." });
        }

        #endregion

        #region System Config CRUD

        [HttpGet("config")]
        public async Task<IActionResult> GetSystemConfig()
        {
            var configs = await _context.SystemConfigs.ToListAsync();
            return Ok(new { success = true, configs });
        }

        [HttpPut("config")]
        public async Task<IActionResult> UpdateSystemConfig([FromBody] SystemConfigUpdateInput input)
        {
            if (input == null || input.Configs == null)
            {
                return BadRequest(new { success = false, message = "Invalid settings data." });
            }

            var beforeConfigs = await _context.SystemConfigs.AsNoTracking().ToListAsync();
            var beforeJson = JsonSerializer.Serialize(beforeConfigs);

            foreach (var item in input.Configs)
            {
                var existing = await _context.SystemConfigs.FindAsync(item.Key);
                if (existing != null)
                {
                    existing.Value = item.Value;
                    existing.UpdatedAt = DateTime.UtcNow;
                    _context.Entry(existing).State = EntityState.Modified;
                }
                else
                {
                    var newConfig = new SystemConfig
                    {
                        Key = item.Key,
                        Value = item.Value,
                        UpdatedAt = DateTime.UtcNow
                    };
                    await _context.SystemConfigs.AddAsync(newConfig);
                }
            }

            await _context.SaveChangesAsync();

            var afterConfigs = await _context.SystemConfigs.AsNoTracking().ToListAsync();
            var afterJson = JsonSerializer.Serialize(afterConfigs);

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "UPDATE_SYSTEM_CONFIG",
                "SystemSettings",
                beforeJson,
                afterJson
            );

            return Ok(new { success = true, message = "System configuration updated successfully." });
        }

        private static readonly string[] AllowedMediaCategories = { "covers", "packages", "banners" };

        [HttpPost("uploads/image")]
        [RequestSizeLimit(10_000_000)] // 10MB limit
        public async Task<IActionResult> UploadMediaImage([FromForm] IFormFile file, [FromQuery] string? category = null)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, message = "No image file uploaded." });
            }

            if (string.IsNullOrWhiteSpace(category) &&
                HttpContext?.Request?.HasFormContentType == true &&
                HttpContext.Request.Form.TryGetValue("category", out var formCategory))
            {
                category = formCategory.ToString();
            }

            var normalizedCategory = string.IsNullOrWhiteSpace(category)
                ? "covers"
                : category.Trim().ToLowerInvariant();

            if (!AllowedMediaCategories.Contains(normalizedCategory))
            {
                return BadRequest(new { success = false, message = "Invalid media category. Allowed values: covers, packages, banners." });
            }

            var allowedExtensions = new[] { ".png", ".jpg", ".jpeg", ".webp" };
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(ext))
            {
                return BadRequest(new { success = false, message = "Invalid file type. Allowed formats: PNG, JPG, WEBP." });
            }

            if (file.Length > 5 * 1024 * 1024)
            {
                return BadRequest(new { success = false, message = "File size exceeds the 5MB limit." });
            }

            if (!await HasValidMediaSignatureAsync(file, ext))
            {
                return BadRequest(new { success = false, message = "Invalid or corrupted image file content." });
            }

            try
            {
                var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var targetDir = Path.Combine(wwwrootPath, "uploads", normalizedCategory);
                if (!Directory.Exists(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var uniqueSuffix = Guid.NewGuid().ToString("N").Substring(0, 8);
                var prefix = normalizedCategory.TrimEnd('s');
                var fileName = $"{prefix}_{timestamp}_{uniqueSuffix}{ext}";
                var targetPath = Path.Combine(targetDir, fileName);

                using (var stream = new FileStream(targetPath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                var relativeUrl = $"/uploads/{normalizedCategory}/{fileName}";

                await _auditLogService.LogActionAsync(
                    GetAdminUsername(),
                    "UPLOAD_MEDIA_IMAGE",
                    $"Media:{normalizedCategory}/{fileName}",
                    null,
                    relativeUrl
                );

                return Ok(new
                {
                    success = true,
                    url = relativeUrl,
                    category = normalizedCategory,
                    message = "Image uploaded successfully."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload media image for category {Category}", normalizedCategory);
                return StatusCode(500, new { success = false, message = $"Failed to save image: {ex.Message}" });
            }
        }

        private static async Task<bool> HasValidMediaSignatureAsync(IFormFile file, string ext)
        {
            var header = new byte[12];
            using var stream = file.OpenReadStream();
            var read = await stream.ReadAsync(header.AsMemory(0, header.Length));
            if (read < 3) return false;

            return ext switch
            {
                ".png" => read >= 4 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47,
                ".jpg" or ".jpeg" => header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
                ".webp" => read >= 12
                    && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
                    && header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50,
                _ => false
            };
        }

        private async Task TryDeleteOrphanedUploadFileAsync(string? imageUrl)
        {
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                return;
            }

            var normalized = imageUrl.Trim();
            var managedPrefixes = new[] { "/uploads/covers/", "/uploads/packages/", "/uploads/banners/" };
            if (!managedPrefixes.Any(prefix => normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var stillReferenced =
                await _context.Courses.AnyAsync(c => c.ImageUrl == normalized) ||
                await _context.CoursePackages.AnyAsync(p => p.ImageUrl == normalized) ||
                await _context.Banners.AnyAsync(b => b.ImageUrl == normalized);

            if (stillReferenced)
            {
                return;
            }

            try
            {
                var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var uploadsRootFull = Path.GetFullPath(Path.Combine(wwwrootPath, "uploads")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var relativePart = normalized.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                var candidateFull = Path.GetFullPath(Path.Combine(wwwrootPath, relativePart));
                if (candidateFull.StartsWith(uploadsRootFull, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(candidateFull))
                {
                    System.IO.File.Delete(candidateFull);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete orphaned uploaded image {ImageUrl}", normalized);
            }
        }

        [HttpPost("config/upload-logo")]
        [RequestSizeLimit(10_000_000)] // 10MB limit
        public async Task<IActionResult> UploadAppLogo([FromForm] IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, message = "No image file uploaded." });
            }

            var allowedExtensions = new[] { ".png", ".jpg", ".jpeg", ".webp", ".svg", ".ico" };
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(ext))
            {
                return BadRequest(new { success = false, message = "Invalid file type. Allowed formats: PNG, JPG, WEBP, SVG, ICO." });
            }

            if (file.Length > 5 * 1024 * 1024)
            {
                return BadRequest(new { success = false, message = "File size exceeds the 5MB limit." });
            }

            try
            {
                var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var brandingDir = Path.Combine(wwwrootPath, "uploads", "branding");
                if (!Directory.Exists(brandingDir))
                {
                    Directory.CreateDirectory(brandingDir);
                }

                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var fileName = $"app_logo_{timestamp}{ext}";
                var targetPath = Path.Combine(brandingDir, fileName);

                using (var stream = new FileStream(targetPath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                // Also save a master_icon.png for launcher rebuild workflows
                var masterIconPath = Path.Combine(brandingDir, "master_icon.png");
                try
                {
                    System.IO.File.Copy(targetPath, masterIconPath, true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to copy master icon in branding directory");
                }

                var relativeUrl = $"/uploads/branding/{fileName}";

                // Update app_logo_url in SystemConfig
                var existing = await _context.SystemConfigs.FindAsync("app_logo_url");
                var beforeValue = existing?.Value;
                if (existing != null)
                {
                    existing.Value = relativeUrl;
                    existing.UpdatedAt = DateTime.UtcNow;
                    _context.Entry(existing).State = EntityState.Modified;
                }
                else
                {
                    var newConfig = new SystemConfig
                    {
                        Key = "app_logo_url",
                        Value = relativeUrl,
                        UpdatedAt = DateTime.UtcNow
                    };
                    await _context.SystemConfigs.AddAsync(newConfig);
                }

                await _context.SaveChangesAsync();

                await _auditLogService.LogActionAsync(
                    GetAdminUsername(),
                    "UPLOAD_APP_LOGO",
                    "SystemSettings:app_logo_url",
                    beforeValue,
                    relativeUrl
                );

                return Ok(new
                {
                    success = true,
                    logo_url = relativeUrl,
                    message = "App icon / branding logo uploaded successfully."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload app logo");
                return StatusCode(500, new { success = false, message = $"Failed to save logo: {ex.Message}" });
            }
        }

        [HttpPost("config/reset-logo")]
        public async Task<IActionResult> ResetAppLogo()
        {
            var existing = await _context.SystemConfigs.FindAsync("app_logo_url");
            var beforeValue = existing?.Value;
            if (existing != null)
            {
                existing.Value = "";
                existing.UpdatedAt = DateTime.UtcNow;
                _context.Entry(existing).State = EntityState.Modified;
                await _context.SaveChangesAsync();
            }

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "RESET_APP_LOGO",
                "SystemSettings:app_logo_url",
                beforeValue,
                ""
            );

            return Ok(new { success = true, message = "App logo reset to default successfully." });
        }

        #endregion

        #region Package Management

        [HttpGet("packages")]
        public async Task<IActionResult> GetAdminPackages([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 100)
        {
            var query = _context.CoursePackages
                .Include(p => p.Items)
                    .ThenInclude(i => i.Course)
                .AsQueryable();

            if (!string.IsNullOrEmpty(search))
            {
                var cleanSearch = search.Trim().ToLower();
                query = query.Where(p => p.Title.ToLower().Contains(cleanSearch) || (p.Category != null && p.Category.ToLower().Contains(cleanSearch)));
            }

            var totalCount = await query.CountAsync();
            var packages = await query
                .OrderBy(p => p.DisplayOrder)
                .ThenByDescending(p => p.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            var result = packages.Select(pkg => new
            {
                id = pkg.Id,
                title = pkg.Title,
                description = pkg.Description,
                category = pkg.Category,
                price = pkg.Price,
                original_price = pkg.OriginalPrice,
                image_url = pkg.ImageUrl,
                is_published = pkg.IsPublished,
                is_archived = pkg.IsArchived,
                display_order = pkg.DisplayOrder,
                allowed_platforms = pkg.AllowedPlatforms,
                min_build_number = pkg.MinBuildNumber,
                created_at = pkg.CreatedAt,
                updated_at = pkg.UpdatedAt,
                courses = pkg.Items.OrderBy(i => i.DisplayOrder).Select(i => new
                {
                    id = i.CourseId,
                    title = i.Course?.Title ?? "Unknown Course",
                    price = i.Course?.Price ?? 0m,
                    card_count = i.Course?.CardCount ?? 0,
                    image_url = i.Course?.ImageUrl,
                    is_published = i.Course?.IsPublished ?? false
                }).ToList()
            });

            return Ok(new
            {
                success = true,
                total_count = totalCount,
                page = page,
                page_size = pageSize,
                packages = result
            });
        }

        [HttpPost("packages")]
        public async Task<IActionResult> CreatePackage([FromBody] CreatePackageInput input)
        {
            if (string.IsNullOrWhiteSpace(input.Title))
            {
                return BadRequest(new { success = false, message = "Package title is required." });
            }

            var distinctCourseIds = input.CourseIds?
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();

            if (distinctCourseIds != null && distinctCourseIds.Count > 0)
            {
                var existingCourseIds = await _context.Courses
                    .Where(c => distinctCourseIds.Contains(c.Id))
                    .Select(c => c.Id)
                    .ToListAsync();

                var missingIds = distinctCourseIds.Except(existingCourseIds).ToList();
                if (missingIds.Count > 0)
                {
                    return BadRequest(new { success = false, message = $"One or more selected courses do not exist: {string.Join(", ", missingIds)}" });
                }
            }

            var package = new CoursePackage
            {
                Id = Guid.NewGuid(),
                Title = input.Title.Trim(),
                Description = input.Description,
                Category = input.Category,
                Price = input.Price,
                OriginalPrice = input.OriginalPrice,
                ImageUrl = string.IsNullOrWhiteSpace(input.ImageUrl) ? null : input.ImageUrl.Trim(),
                IsPublished = input.IsPublished,
                DisplayOrder = input.DisplayOrder,
                AllowedPlatforms = !string.IsNullOrWhiteSpace(input.AllowedPlatforms) ? input.AllowedPlatforms.Trim() : "zarinpal,bazaar,myket,googleplay,ios",
                MinBuildNumber = input.MinBuildNumber ?? 0,
                CreatedAt = DateTime.UtcNow
            };

            if (distinctCourseIds != null && distinctCourseIds.Count > 0)
            {
                int order = 0;
                foreach (var courseId in distinctCourseIds)
                {
                    package.Items.Add(new CoursePackageItem
                    {
                        PackageId = package.Id,
                        CourseId = courseId,
                        DisplayOrder = order++
                    });
                }
            }

            await _context.CoursePackages.AddAsync(package);
            await _context.SaveChangesAsync();

            var packageSnapshot = new
            {
                package.Id,
                package.Title,
                package.Description,
                package.Category,
                package.Price,
                package.OriginalPrice,
                package.ImageUrl,
                package.IsPublished,
                package.IsArchived,
                package.DisplayOrder,
                package.AllowedPlatforms,
                CourseIds = package.Items.OrderBy(i => i.DisplayOrder).Select(i => i.CourseId).ToList()
            };

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "CREATE_PACKAGE",
                $"Package:{package.Id}",
                null,
                JsonSerializer.Serialize(packageSnapshot)
            );

            return Ok(new { success = true, message = "Package created successfully.", package_id = package.Id });
        }

        [HttpPut("packages/{id:guid}")]
        public async Task<IActionResult> UpdatePackage(Guid id, [FromBody] UpdatePackageInput input)
        {
            var package = await _context.CoursePackages
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (package == null)
            {
                return NotFound(new { success = false, message = "Package not found." });
            }

            var beforeSnapshot = new
            {
                package.Id,
                package.Title,
                package.Description,
                package.Category,
                package.Price,
                package.OriginalPrice,
                package.ImageUrl,
                package.IsPublished,
                package.IsArchived,
                package.DisplayOrder,
                package.AllowedPlatforms,
                CourseIds = package.Items.OrderBy(i => i.DisplayOrder).Select(i => i.CourseId).ToList()
            };
            var beforeJson = JsonSerializer.Serialize(beforeSnapshot);

            var previousImageUrl = package.ImageUrl;
            if (!string.IsNullOrWhiteSpace(input.Title)) package.Title = input.Title.Trim();
            if (input.Description != null) package.Description = input.Description;
            if (input.Category != null) package.Category = input.Category;
            if (input.Price.HasValue) package.Price = input.Price.Value;
            if (input.OriginalPrice.HasValue) package.OriginalPrice = input.OriginalPrice.Value;
            if (input.ImageUrl != null) package.ImageUrl = string.IsNullOrWhiteSpace(input.ImageUrl) ? null : input.ImageUrl.Trim();
            if (input.IsPublished.HasValue) package.IsPublished = input.IsPublished.Value;
            if (input.IsArchived.HasValue) package.IsArchived = input.IsArchived.Value;
            if (input.DisplayOrder.HasValue) package.DisplayOrder = input.DisplayOrder.Value;
            if (input.AllowedPlatforms != null) package.AllowedPlatforms = input.AllowedPlatforms.Trim();
            if (input.MinBuildNumber.HasValue) package.MinBuildNumber = input.MinBuildNumber.Value;
            package.UpdatedAt = DateTime.UtcNow;

            if (input.CourseIds != null)
            {
                var distinctCourseIds = input.CourseIds
                    .Where(cid => cid != Guid.Empty)
                    .Distinct()
                    .ToList();

                if (distinctCourseIds.Count > 0)
                {
                    var existingCourseIds = await _context.Courses
                        .Where(c => distinctCourseIds.Contains(c.Id))
                        .Select(c => c.Id)
                        .ToListAsync();

                    var missingIds = distinctCourseIds.Except(existingCourseIds).ToList();
                    if (missingIds.Count > 0)
                    {
                        return BadRequest(new { success = false, message = $"One or more selected courses do not exist: {string.Join(", ", missingIds)}" });
                    }
                }

                // Diffing: remove items that are no longer in distinctCourseIds
                var itemsToRemove = package.Items
                    .Where(i => !distinctCourseIds.Contains(i.CourseId))
                    .ToList();

                foreach (var item in itemsToRemove)
                {
                    _context.CoursePackageItems.Remove(item);
                }

                // Update display order for existing retained items and add newly selected courses
                for (int order = 0; order < distinctCourseIds.Count; order++)
                {
                    var courseId = distinctCourseIds[order];
                    var existingItem = package.Items.FirstOrDefault(i => i.CourseId == courseId);
                    if (existingItem != null)
                    {
                        existingItem.DisplayOrder = order;
                    }
                    else
                    {
                        package.Items.Add(new CoursePackageItem
                        {
                            PackageId = package.Id,
                            CourseId = courseId,
                            DisplayOrder = order
                        });
                    }
                }
            }

            await _context.SaveChangesAsync();

            if (!string.Equals(previousImageUrl, package.ImageUrl, StringComparison.OrdinalIgnoreCase))
            {
                await TryDeleteOrphanedUploadFileAsync(previousImageUrl);
            }

            var afterSnapshot = new
            {
                package.Id,
                package.Title,
                package.Description,
                package.Category,
                package.Price,
                package.OriginalPrice,
                package.ImageUrl,
                package.IsPublished,
                package.IsArchived,
                package.DisplayOrder,
                package.AllowedPlatforms,
                CourseIds = package.Items.OrderBy(i => i.DisplayOrder).Select(i => i.CourseId).ToList()
            };
            var afterJson = JsonSerializer.Serialize(afterSnapshot);

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "UPDATE_PACKAGE",
                $"Package:{package.Id}",
                beforeJson,
                afterJson
            );

            return Ok(new { success = true, message = "Package updated successfully." });
        }

        [HttpDelete("packages/{id:guid}")]
        public async Task<IActionResult> DeletePackage(Guid id)
        {
            var package = await _context.CoursePackages.FindAsync(id);
            if (package == null)
            {
                return NotFound(new { success = false, message = "Package not found." });
            }

            var beforeSnapshot = new
            {
                package.Id,
                package.Title,
                package.IsPublished,
                package.IsArchived
            };
            var beforeJson = JsonSerializer.Serialize(beforeSnapshot);

            package.IsArchived = true;
            package.IsPublished = false;
            package.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            var afterSnapshot = new
            {
                package.Id,
                package.Title,
                package.IsPublished,
                package.IsArchived
            };
            var afterJson = JsonSerializer.Serialize(afterSnapshot);

            await _auditLogService.LogActionAsync(
                GetAdminUsername(),
                "ARCHIVE_PACKAGE",
                $"Package:{id}",
                beforeJson,
                afterJson
            );

            return Ok(new { success = true, message = "Package archived successfully." });
        }

        #endregion
    }

    #region Input DTOs

    public class CreatePackageInput
    {
        public string Title { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? Category { get; set; }
        public decimal Price { get; set; }
        public decimal? OriginalPrice { get; set; }
        public string? ImageUrl { get; set; }
        public bool IsPublished { get; set; } = true;
        public int DisplayOrder { get; set; } = 0;
        public string? AllowedPlatforms { get; set; }
        public int? MinBuildNumber { get; set; }
        public System.Collections.Generic.List<Guid>? CourseIds { get; set; }
    }

    public class UpdatePackageInput
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }
        public decimal? Price { get; set; }
        public decimal? OriginalPrice { get; set; }
        public string? ImageUrl { get; set; }
        public bool? IsPublished { get; set; }
        public bool? IsArchived { get; set; }
        public int? DisplayOrder { get; set; }
        public string? AllowedPlatforms { get; set; }
        public int? MinBuildNumber { get; set; }
        public System.Collections.Generic.List<Guid>? CourseIds { get; set; }
    }

    public class AdminCourseUpdateInput
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }
        public string? Difficulty { get; set; }
        public decimal? Price { get; set; }
        public string? ImageUrl { get; set; }
        public bool? IsPublished { get; set; }
        public bool? IsCriticalUpdate { get; set; }
        public string? AllowedPlatforms { get; set; }
        public int? MinBuildNumber { get; set; }
        public bool? IsBundleOnly { get; set; }
    }

    public class AdminUserUpdateInput
    {
        public string? Username { get; set; }
        public string? Interests { get; set; }
        public string? EducationalField { get; set; }
        public string? EducationalLevel { get; set; }
        public bool? IsAdmin { get; set; }
    }

    public class ToggleCourseAccessInput
    {
        public bool GrantAccess { get; set; }
        public string? Reason { get; set; }
    }

    public class WipeUserPurchasesInput
    {
        public string? Reason { get; set; }
    }

    public class QuickGrantInput
    {
        public string MobileNumber { get; set; } = string.Empty;
        public Guid? CourseId { get; set; }
        public Guid? PackageId { get; set; }
        public string? Reason { get; set; }
    }

    public class UpdateReportStatusInput
    {
        public string? Status { get; set; } // 'PENDING', 'REVIEWED', 'RESOLVED'
    }

    public class AnnouncementInput
    {
        public string Title { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
    }

    public class BannerInput
    {
        public string ImageUrl { get; set; } = string.Empty;
        public string? LinkUrl { get; set; }
        public int DisplayOrder { get; set; }
        public bool? IsActive { get; set; }
    }

    public class SystemConfigUpdateInput
    {
        public System.Collections.Generic.List<SystemConfigItemInput>? Configs { get; set; }
    }

    public class SystemConfigItemInput
    {
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    public class AdminPurchaseDto
    {
        public Guid purchase_id { get; set; }
        public Guid user_id { get; set; }
        public string? username { get; set; }
        public string? mobile_number { get; set; }
        public Guid course_id { get; set; }
        public string course_title { get; set; } = string.Empty;
        public decimal course_price { get; set; }
        public string? payment_provider { get; set; }
        public string? transaction_id { get; set; }
        public string? status { get; set; }
        public DateTime purchased_at { get; set; }
    }

    #endregion
}
