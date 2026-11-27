using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using LeitnerPlatform.API.Controllers.v1;
using LeitnerPlatform.Core.Entities;
using LeitnerPlatform.Core.Interfaces;
using LeitnerPlatform.Data;

namespace LeitnerPlatform.Tests
{
    public class CourseTests
    {
        private LeitnerDbContext GetDatabaseContext()
        {
            var options = new DbContextOptionsBuilder<LeitnerDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            
            var databaseContext = new LeitnerDbContext(options);
            databaseContext.Database.EnsureCreated();
            return databaseContext;
        }

        [Fact]
        public async Task CourseController_GetCourses_ShouldReturnCatalogAndCheckPurchases()
        {
            // Arrange
            var db = GetDatabaseContext();
            var userId = Guid.NewGuid();

            var courseFree = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Free Course",
                Price = 0.00m,
                IsPublished = true,
                CreatedAt = DateTime.UtcNow
            };

            var coursePaidUnpurchased = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Paid Unpurchased Course",
                Price = 100.00m,
                IsPublished = true,
                CreatedAt = DateTime.UtcNow
            };

            var coursePaidPurchased = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Paid Purchased Course",
                Price = 200.00m,
                IsPublished = true,
                CreatedAt = DateTime.UtcNow
            };

            await db.Courses.AddRangeAsync(courseFree, coursePaidUnpurchased, coursePaidPurchased);

            // Add purchase for PaidPurchased
            var purchase = new Purchase
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                CourseId = coursePaidPurchased.Id,
                PaymentProvider = "DIRECT",
                TransactionId = "TX_TEST_123",
                Status = "COMPLETED",
                PurchasedAt = DateTime.UtcNow
            };
            await db.Purchases.AddAsync(purchase);
            await db.SaveChangesAsync();

            var controller = new CourseController(db);
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            // Act
            var result = await controller.GetCourses();

            // Assert
            var okResult = Assert.IsType<OkObjectResult>(result);
            var catalog = Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(okResult.Value).ToList();

            Assert.Equal(3, catalog.Count);

            // Verify properties
            foreach (var item in catalog)
            {
                var type = item.GetType();
                var id = (Guid)type.GetProperty("id")!.GetValue(item)!;
                var isPurchased = (bool)type.GetProperty("is_purchased")!.GetValue(item)!;

                if (id == courseFree.Id)
                {
                    Assert.True(isPurchased);
                }
                else if (id == coursePaidUnpurchased.Id)
                {
                    Assert.False(isPurchased);
                }
                else if (id == coursePaidPurchased.Id)
                {
                    Assert.True(isPurchased);
                }
            }
        }

        [Fact]
        public async Task CourseController_RequestDownloadToken_ShouldBlockUnpurchased()
        {
            // Arrange
            var db = GetDatabaseContext();
            var userId = Guid.NewGuid();

            var coursePaid = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Paid Course",
                Price = 150.00m,
                IsPublished = true,
                DownloadUrl = "/courses/paid.zip",
                ChecksumSha256 = "sha256_paid_checksum",
                CreatedAt = DateTime.UtcNow
            };

            var wwwrootPaid = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "courses");
            Directory.CreateDirectory(wwwrootPaid);
            var dummyZipPath = Path.Combine(wwwrootPaid, "paid.zip");
            if (!File.Exists(dummyZipPath))
            {
                File.WriteAllBytes(dummyZipPath, new byte[] { 1, 2, 3, 4 });
            }

            await db.Courses.AddAsync(coursePaid);
            await db.SaveChangesAsync();

            var controller = new CourseController(db);
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            // Act - Download Paid Unpurchased Course
            var result = await controller.RequestDownloadToken(coursePaid.Id);

            // Assert
            var forbiddenResult = Assert.IsType<ObjectResult>(result);
            Assert.Equal(403, forbiddenResult.StatusCode);

            // Act - After purchase
            var purchase = new Purchase
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                CourseId = coursePaid.Id,
                PaymentProvider = "DIRECT",
                TransactionId = "TX_PAID_OK",
                Status = "COMPLETED",
                PurchasedAt = DateTime.UtcNow
            };
            await db.Purchases.AddAsync(purchase);
            await db.SaveChangesAsync();

            var okResult = await controller.RequestDownloadToken(coursePaid.Id);
            var successResult = Assert.IsType<OkObjectResult>(okResult);
            
            var type = successResult.Value!.GetType();
            var checksum = (string)type.GetProperty("checksum")!.GetValue(successResult.Value)!;
            var token = (string)type.GetProperty("token")!.GetValue(successResult.Value)!;

            Assert.Equal("sha256_paid_checksum", checksum);
            Assert.StartsWith("temp_sec_token_", token);
        }

        [Fact]
        public async Task AdminController_UpdateCourse_ShouldModifyAndLog()
        {
            // Arrange
            var db = GetDatabaseContext();
            var course = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Old Title",
                Category = "Old Category",
                Price = 50.00m,
                IsPublished = false,
                CreatedAt = DateTime.UtcNow
            };
            await db.Courses.AddAsync(course);
            await db.SaveChangesAsync();

            var mockEventBus = new Mock<IEventBus>();
            var mockAudit = new Mock<IAuditLogService>();
            
            mockAudit.Setup(a => a.LogActionAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()
            )).Returns(Task.CompletedTask);

            var controller = new AdminController(db, mockEventBus.Object, mockAudit.Object, Mock.Of<ILogger<AdminController>>());
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "test_admin")
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            var updateInput = new AdminCourseUpdateInput
            {
                Title = "New Title",
                Price = 120.00m,
                IsPublished = true
            };

            // Act
            var result = await controller.UpdateCourse(course.Id, updateInput);

            // Assert
            var okResult = Assert.IsType<OkObjectResult>(result);
            var updated = await db.Courses.FindAsync(course.Id);

            Assert.NotNull(updated);
            Assert.Equal("New Title", updated.Title);
            Assert.Equal(120.00m, updated.Price);
            Assert.True(updated.IsPublished);
            Assert.Equal("Old Category", updated.Category); // Retained

            // Verify Audit Log Call
            mockAudit.Verify(a => a.LogActionAsync(
                "test_admin",
                "UPDATE_COURSE_METADATA",
                $"Course:{course.Id}",
                It.Is<string>(s => s.Contains("Old Title")),
                It.Is<string>(s => s.Contains("New Title"))
            ), Times.Once);
        }

        [Fact]
        public async Task AdminController_DeleteCourse_ShouldDeleteAndLog()
        {
            // Arrange
            var db = GetDatabaseContext();
            var course = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Course to Delete",
                CreatedAt = DateTime.UtcNow
            };
            await db.Courses.AddAsync(course);
            await db.SaveChangesAsync();

            var mockEventBus = new Mock<IEventBus>();
            var mockAudit = new Mock<IAuditLogService>();

            var controller = new AdminController(db, mockEventBus.Object, mockAudit.Object, Mock.Of<ILogger<AdminController>>());
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "test_admin")
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            // Act
            var result = await controller.DeleteCourse(course.Id);

            // Assert
            var okResult = Assert.IsType<OkObjectResult>(result);
            var updated = await db.Courses.FindAsync(course.Id);
            Assert.NotNull(updated);
            Assert.True(updated.IsArchived);

            mockAudit.Verify(a => a.LogActionAsync(
                "test_admin",
                "ARCHIVE_COURSE",
                $"Course:{course.Id}",
                It.Is<string>(s => s.Contains("Course to Delete")),
                It.Is<string>(s => s.Contains("true"))
            ), Times.Once);
        }

        [Fact]
        public async Task CourseController_SubmitReport_ShouldStoreReport()
        {
            // Arrange
            var db = GetDatabaseContext();
            var userId = Guid.NewGuid();
            var courseId = Guid.NewGuid();

            var course = new Course
            {
                Id = courseId,
                Title = "Reported Course",
                Price = 0.00m,
                IsPublished = true,
                CreatedAt = DateTime.UtcNow
            };
            await db.Courses.AddAsync(course);
            await db.SaveChangesAsync();

            var controller = new CourseController(db);
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            var reportInput = new SubmitReportInput
            {
                CourseId = courseId,
                CardNumber = 42,
                ReportText = "Typo in answer field."
            };

            // Act
            var result = await controller.SubmitReport(reportInput);

            // Assert
            var okResult = Assert.IsType<OkObjectResult>(result);
            var resultValue = okResult.Value;
            var type = resultValue!.GetType();
            var success = (bool)type.GetProperty("success")!.GetValue(resultValue)!;
            var reportId = (Guid)type.GetProperty("report_id")!.GetValue(resultValue)!;

            Assert.True(success);
            Assert.NotEqual(Guid.Empty, reportId);

            var storedReport = await db.FlashcardReports.FindAsync(reportId);
            Assert.NotNull(storedReport);
            Assert.Equal(userId, storedReport.UserId);
            Assert.Equal(courseId, storedReport.CourseId);
            Assert.Equal(42, storedReport.CardNumber);
            Assert.Equal("Typo in answer field.", storedReport.ReportText);
            Assert.Equal("PENDING", storedReport.Status);
        }

        [Fact]
        public async Task Course_AllowedPlatforms_ShouldDefaultAndPersistCorrectly()
        {
            // Arrange
            var db = GetDatabaseContext();
            var course = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Multi-Platform Targeted Course",
                Price = 50000m,
                IsPublished = true,
                CreatedAt = DateTime.UtcNow
            };

            // Assert entity default
            Assert.Equal("zarinpal,bazaar,myket,googleplay,ios", course.AllowedPlatforms);

            // Act & Assert Custom Platform Persistence
            course.AllowedPlatforms = "zarinpal,bazaar";
            await db.Courses.AddAsync(course);
            await db.SaveChangesAsync();

            var loaded = await db.Courses.FindAsync(course.Id);
            Assert.NotNull(loaded);
            Assert.Equal("zarinpal,bazaar", loaded.AllowedPlatforms);
        }

        [Fact]
        public void DatabaseMigration_V18_ShouldExistAndContainValidSql()
        {
            var baseDir = AppContext.BaseDirectory;
            var pathsToTry = new[]
            {
                System.IO.Path.Combine(baseDir, "..", "..", "..", "..", "deployment", "db", "migrations", "V18__Add_Course_Allowed_Platforms.sql"),
                System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "deployment", "db", "migrations", "V18__Add_Course_Allowed_Platforms.sql"),
                System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "..", "deployment", "db", "migrations", "V18__Add_Course_Allowed_Platforms.sql"),
                System.IO.Path.Combine(baseDir, "..", "..", "..", "..", "..", "deployment", "db", "migrations", "V18__Add_Course_Allowed_Platforms.sql")
            };

            string? foundPath = pathsToTry.FirstOrDefault(p => System.IO.File.Exists(System.IO.Path.GetFullPath(p)));
            Assert.NotNull(foundPath);

            var sql = System.IO.File.ReadAllText(foundPath);
            Assert.Contains("ALTER TABLE courses", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("allowed_platforms", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("UPDATE courses", sql, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task CourseController_GetCourses_WithPlatformFilter_ShouldFilterCorrectly()
        {
            // Arrange
            var db = GetDatabaseContext();
            var userId = Guid.NewGuid();

            var courseZarinpalOnly = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Zarinpal Direct Course",
                Price = 10000m,
                IsPublished = true,
                AllowedPlatforms = "zarinpal",
                CreatedAt = DateTime.UtcNow
            };

            var courseBazaarOnly = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Bazaar Exclusive Course",
                Price = 20000m,
                IsPublished = true,
                AllowedPlatforms = "bazaar",
                CreatedAt = DateTime.UtcNow
            };

            var courseMulti = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Multi-Store Course",
                Price = 30000m,
                IsPublished = true,
                AllowedPlatforms = "zarinpal,bazaar,myket",
                CreatedAt = DateTime.UtcNow
            };

            await db.Courses.AddRangeAsync(courseZarinpalOnly, courseBazaarOnly, courseMulti);
            await db.SaveChangesAsync();

            var controller = new CourseController(db);
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            // Act 1: Query with platform = "bazaar"
            var resultBazaar = await controller.GetCourses(platform: "bazaar");
            var okBazaar = Assert.IsType<OkObjectResult>(resultBazaar);
            var listBazaar = (Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(okBazaar.Value)).ToList();

            // Assert 1: Only BazaarOnly and Multi are returned
            Assert.Equal(2, listBazaar.Count);
            Assert.DoesNotContain(listBazaar, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Zarinpal Direct Course");
            Assert.Contains(listBazaar, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Bazaar Exclusive Course");
            Assert.Contains(listBazaar, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Multi-Store Course");

            // Act 2: Query with X-App-Platform header = "premium" (maps to zarinpal)
            controller.ControllerContext.HttpContext.Request.Headers["X-App-Platform"] = "premium";
            var resultPremiumHeader = await controller.GetCourses();
            var okPremium = Assert.IsType<OkObjectResult>(resultPremiumHeader);
            var listPremium = (Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(okPremium.Value)).ToList();

            // Assert 2: ZarinpalDirect and Multi are returned, BazaarExclusive is excluded
            Assert.Equal(2, listPremium.Count);
            Assert.Contains(listPremium, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Zarinpal Direct Course");
            Assert.DoesNotContain(listPremium, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Bazaar Exclusive Course");
            Assert.Contains(listPremium, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Multi-Store Course");
        }

        [Fact]
        public async Task CourseController_GetCourses_WithMinBuildNumber_FiltersLegacyClients()
        {
            // Arrange
            var db = GetDatabaseContext();
            var userId = Guid.NewGuid();

            var legacyCourse = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Legacy Course",
                Price = 10000m,
                IsPublished = true,
                MinBuildNumber = 0,
                CreatedAt = DateTime.UtcNow
            };

            var newVersionCourse = new Course
            {
                Id = Guid.NewGuid(),
                Title = "New Version Course",
                Price = 25000m,
                IsPublished = true,
                MinBuildNumber = 4,
                CreatedAt = DateTime.UtcNow
            };

            var purchasedNewCourse = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Purchased New Course",
                Price = 35000m,
                IsPublished = true,
                MinBuildNumber = 4,
                CreatedAt = DateTime.UtcNow
            };

            await db.Courses.AddRangeAsync(legacyCourse, newVersionCourse, purchasedNewCourse);
            // Add a completed purchase for purchasedNewCourse
            await db.Purchases.AddAsync(new Purchase
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                CourseId = purchasedNewCourse.Id,
                Status = "COMPLETED",
                PaymentProvider = "BAZAAR",
                TransactionId = "TX_TEST_MIN_BUILD",
                PurchasedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new CourseController(db);
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            // Act 1: Legacy client with build number 3 (or no header)
            controller.ControllerContext.HttpContext.Request.Headers["X-App-Build-Number"] = "3";
            var resultBuild3 = await controller.GetCourses();
            var okBuild3 = Assert.IsType<OkObjectResult>(resultBuild3);
            var listBuild3 = (Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(okBuild3.Value)).ToList();

            // Assert 1: LegacyCourse and PurchasedNewCourse are returned; unpurchased NewVersionCourse is hidden
            Assert.Equal(2, listBuild3.Count);
            Assert.Contains(listBuild3, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Legacy Course");
            Assert.Contains(listBuild3, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "Purchased New Course");
            Assert.DoesNotContain(listBuild3, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "New Version Course");

            // Act 2: Client updated to build number 4
            controller.ControllerContext.HttpContext.Request.Headers["X-App-Build-Number"] = "4";
            var resultBuild4 = await controller.GetCourses();
            var okBuild4 = Assert.IsType<OkObjectResult>(resultBuild4);
            var listBuild4 = (Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(okBuild4.Value)).ToList();

            // Assert 2: All 3 courses are returned now
            Assert.Equal(3, listBuild4.Count);
            Assert.Contains(listBuild4, item => (string)item.GetType().GetProperty("title")!.GetValue(item)! == "New Version Course");
        }

        [Fact]
        public async Task CourseController_SearchCards_ShouldReturnOwnedCardsAndSafeCatalogCounts()
        {
            // Arrange
            var db = GetDatabaseContext();
            var userId = Guid.NewGuid();

            var freeCourse = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Free Grammar",
                Price = 0m,
                IsPublished = true,
                AllowedPlatforms = "zarinpal,bazaar",
                CreatedAt = DateTime.UtcNow
            };

            var purchasedNotDownloaded = new Course
            {
                Id = Guid.NewGuid(),
                Title = "504 Essential Words",
                Price = 50000m,
                IsPublished = true,
                AllowedPlatforms = "zarinpal,bazaar",
                CreatedAt = DateTime.UtcNow
            };

            var unpurchasedPaidCourse = new Course
            {
                Id = Guid.NewGuid(),
                Title = "IELTS Academic Masterclass",
                Price = 120000m,
                IsPublished = true,
                AllowedPlatforms = "zarinpal,bazaar",
                CreatedAt = DateTime.UtcNow
            };

            var bundleOnlyCourse = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Bundle Secret Grammar",
                Price = 80000m,
                IsPublished = true,
                IsBundleOnly = true,
                AllowedPlatforms = "zarinpal,bazaar",
                CreatedAt = DateTime.UtcNow
            };

            var archivedUnpurchased = new Course
            {
                Id = Guid.NewGuid(),
                Title = "Archived Hidden Course",
                Price = 40000m,
                IsPublished = true,
                IsArchived = true,
                AllowedPlatforms = "zarinpal,bazaar",
                CreatedAt = DateTime.UtcNow
            };

            await db.Courses.AddRangeAsync(
                freeCourse,
                purchasedNotDownloaded,
                unpurchasedPaidCourse,
                bundleOnlyCourse,
                archivedUnpurchased);

            var bundlePkg = new CoursePackage
            {
                Id = Guid.NewGuid(),
                Title = "Pro Bundle",
                Price = 100000m,
                IsPublished = true,
                AllowedPlatforms = "zarinpal,bazaar",
                CreatedAt = DateTime.UtcNow
            };
            await db.CoursePackages.AddAsync(bundlePkg);
            await db.CoursePackageItems.AddAsync(new CoursePackageItem
            {
                PackageId = bundlePkg.Id,
                CourseId = bundleOnlyCourse.Id,
                DisplayOrder = 0
            });

            await db.Purchases.AddAsync(new Purchase
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                CourseId = purchasedNotDownloaded.Id,
                PaymentProvider = "ZARINPAL",
                TransactionId = "TX_OWNED_504",
                Status = "COMPLETED",
                PurchasedAt = DateTime.UtcNow
            });

            await db.Cards.AddRangeAsync(
                new Card
                {
                    Id = Guid.NewGuid(),
                    CourseId = freeCourse.Id,
                    CardNumber = 1,
                    QuestionText = "Present tense example",
                    AnswerText = "I study English every day."
                },
                new Card
                {
                    Id = Guid.NewGuid(),
                    CourseId = purchasedNotDownloaded.Id,
                    CardNumber = 12,
                    QuestionText = "Abundant meaning",
                    AnswerText = "Existing in large quantities; present everywhere."
                },
                new Card
                {
                    Id = Guid.NewGuid(),
                    CourseId = unpurchasedPaidCourse.Id,
                    CardNumber = 3,
                    QuestionText = "Present arguments clearly in essay",
                    AnswerText = "Secret paid answer that must not leak"
                },
                new Card
                {
                    Id = Guid.NewGuid(),
                    CourseId = bundleOnlyCourse.Id,
                    CardNumber = 5,
                    QuestionText = "Present participle usage in bundle",
                    AnswerText = "Secret bundle answer that must not leak"
                },
                new Card
                {
                    Id = Guid.NewGuid(),
                    CourseId = archivedUnpurchased.Id,
                    CardNumber = 8,
                    QuestionText = "Present in archived course",
                    AnswerText = "Must never appear"
                });

            await db.SaveChangesAsync();

            var controller = new CourseController(db);
            var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "TestAuth"));
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };
            controller.ControllerContext.HttpContext.Request.Headers["X-App-Platform"] = "zarinpal";

            // Act
            var actionResult = await controller.SearchCards(q: "present");

            // Assert
            var okResult = Assert.IsType<OkObjectResult>(actionResult);
            var payload = okResult.Value!;
            var ownedCards = (Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(
                payload.GetType().GetProperty("owned_cards")!.GetValue(payload)!)).ToList();
            var catalogMatches = (Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<object>>(
                payload.GetType().GetProperty("catalog_course_matches")!.GetValue(payload)!)).ToList();

            // Owned cards: freeCourse (#1) + purchasedNotDownloaded (#12)
            Assert.Equal(2, ownedCards.Count);
            Assert.Contains(ownedCards, item => (Guid)item.GetType().GetProperty("course_id")!.GetValue(item)! == freeCourse.Id);
            Assert.Contains(ownedCards, item => (Guid)item.GetType().GetProperty("course_id")!.GetValue(item)! == purchasedNotDownloaded.Id);

            // Unpurchased catalog courses: unpurchasedPaidCourse (1) + bundleOnlyCourse (1); archivedUnpurchased excluded
            Assert.Equal(2, catalogMatches.Count);
            Assert.Contains(catalogMatches, item =>
                (Guid)item.GetType().GetProperty("course_id")!.GetValue(item)! == unpurchasedPaidCourse.Id &&
                (int)item.GetType().GetProperty("match_count")!.GetValue(item)! == 1);
            Assert.Contains(catalogMatches, item =>
                (Guid)item.GetType().GetProperty("course_id")!.GetValue(item)! == bundleOnlyCourse.Id &&
                (bool)item.GetType().GetProperty("is_bundle_only")!.GetValue(item)! == true);
            Assert.DoesNotContain(catalogMatches, item =>
                (Guid)item.GetType().GetProperty("course_id")!.GetValue(item)! == archivedUnpurchased.Id);

            // Ensure unpurchased answers are not exposed anywhere in catalog_course_matches
            foreach (var match in catalogMatches)
            {
                Assert.Null(match.GetType().GetProperty("answer_text"));
                Assert.Null(match.GetType().GetProperty("question_text"));
            }
        }
    }
}
