using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using LeitnerPlatform.Core.Entities;
using LeitnerPlatform.Core.Interfaces;

namespace LeitnerPlatform.API.Controllers.v1
{
    [Authorize]
    [ApiController]
    [Route("api/v1/user")]
    [EnableRateLimiting("GeneralRateLimit")]
    public class UserController : ControllerBase
    {
        private readonly IUserRepository _userRepository;
        private readonly ILogger<UserController>? _logger;

        public UserController(IUserRepository userRepository, ILogger<UserController>? logger = null)
        {
            _userRepository = userRepository;
            _logger = logger;
        }

        [HttpGet("profile")]
        public async Task<IActionResult> GetProfile()
        {
            var userId = GetUserId();
            if (userId == Guid.Empty)
            {
                return Unauthorized(new { success = false, message = "User not found or token invalid." });
            }

            var user = await _userRepository.GetByIdAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User profile not found." });
            }

            return Ok(new
            {
                id = user.Id,
                username = user.Username,
                mobile_number = user.MobileNumber,
                interests = user.Interests,
                educational_field = user.EducationalField,
                educational_level = user.EducationalLevel,
                profile_picture_url = user.ProfilePictureUrl,
                created_at = user.CreatedAt
            });
        }

        [HttpPut("profile")]
        public async Task<IActionResult> UpdateProfile([FromBody] ProfileUpdateInput input)
        {
            var userId = GetUserId();
            if (userId == Guid.Empty)
            {
                return Unauthorized(new { success = false, message = "User not found or token invalid." });
            }

            if (string.IsNullOrEmpty(input.Username))
            {
                return BadRequest(new { success = false, message = "Username cannot be empty." });
            }

            var user = await _userRepository.GetByIdAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User profile not found." });
            }

            // Update allowed fields (ignoring/discarding any changes to mobile number)
            user.Username = input.Username;
            user.Interests = input.Interests;
            user.EducationalField = input.EducationalField;
            user.EducationalLevel = input.EducationalLevel;
            if (input.ProfilePictureUrl != null)
            {
                user.ProfilePictureUrl = input.ProfilePictureUrl;
            }

            await _userRepository.UpdateAsync(user);
            await _userRepository.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                message = "Profile updated successfully.",
                profile = new
                {
                    id = user.Id,
                    username = user.Username,
                    mobile_number = user.MobileNumber,
                    interests = user.Interests,
                    educational_field = user.EducationalField,
                    educational_level = user.EducationalLevel,
                    profile_picture_url = user.ProfilePictureUrl,
                    created_at = user.CreatedAt
                }
            });
        }

        [HttpPost("avatar")]
        [RequestSizeLimit(10_000_000)] // 10MB limit
        public async Task<IActionResult> UploadAvatar([FromForm] Microsoft.AspNetCore.Http.IFormFile file)
        {
            var userId = GetUserId();
            if (userId == Guid.Empty)
            {
                return Unauthorized(new { success = false, message = "User not found or token invalid." });
            }

            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, message = "No image file uploaded." });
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

            if (!await HasValidImageSignatureAsync(file, ext))
            {
                return BadRequest(new { success = false, message = "Invalid or corrupted image file content." });
            }

            var user = await _userRepository.GetByIdAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User profile not found." });
            }

            try
            {
                var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var avatarsDir = Path.Combine(wwwrootPath, "uploads", "avatars");
                if (!Directory.Exists(avatarsDir))
                {
                    Directory.CreateDirectory(avatarsDir);
                }

                var previousAvatarUrl = user.ProfilePictureUrl;
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var uniqueSuffix = Guid.NewGuid().ToString("N").Substring(0, 6);
                var fileName = $"avatar_{user.Id}_{timestamp}_{uniqueSuffix}{ext}";
                var targetPath = Path.Combine(avatarsDir, fileName);

                using (var stream = new FileStream(targetPath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                var relativeUrl = $"/uploads/avatars/{fileName}";
                user.ProfilePictureUrl = relativeUrl;

                await _userRepository.UpdateAsync(user);
                await _userRepository.SaveChangesAsync();

                // Delete previous avatar only after the replacement file and DB update succeed
                TryDeleteManagedAvatarFile(avatarsDir, previousAvatarUrl, fileName);

                return Ok(new
                {
                    success = true,
                    message = "Avatar uploaded successfully.",
                    profile_picture_url = relativeUrl,
                    profile = new
                    {
                        id = user.Id,
                        username = user.Username,
                        mobile_number = user.MobileNumber,
                        interests = user.Interests,
                        educational_field = user.EducationalField,
                        educational_level = user.EducationalLevel,
                        profile_picture_url = user.ProfilePictureUrl,
                        created_at = user.CreatedAt
                    }
                });
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to upload avatar for user {UserId}", userId);
                return StatusCode(500, new { success = false, message = $"Failed to upload avatar: {ex.Message}" });
            }
        }

        [HttpDelete("avatar")]
        public async Task<IActionResult> DeleteAvatar()
        {
            var userId = GetUserId();
            if (userId == Guid.Empty)
            {
                return Unauthorized(new { success = false, message = "User not found or token invalid." });
            }

            var user = await _userRepository.GetByIdAsync(userId);
            if (user == null)
            {
                return NotFound(new { success = false, message = "User profile not found." });
            }

            var previousAvatarUrl = user.ProfilePictureUrl;
            user.ProfilePictureUrl = null;
            await _userRepository.UpdateAsync(user);
            await _userRepository.SaveChangesAsync();

            var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
            var avatarsDir = Path.Combine(wwwrootPath, "uploads", "avatars");
            TryDeleteManagedAvatarFile(avatarsDir, previousAvatarUrl, currentFileName: null);

            return Ok(new { success = true, message = "Avatar removed successfully." });
        }

        private static async Task<bool> HasValidImageSignatureAsync(Microsoft.AspNetCore.Http.IFormFile file, string ext)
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

        private static void TryDeleteManagedAvatarFile(string avatarsDir, string? avatarUrl, string? currentFileName)
        {
            if (string.IsNullOrEmpty(avatarUrl) || !avatarUrl.StartsWith("/uploads/avatars/", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var fileName = Path.GetFileName(avatarUrl);
            if (string.IsNullOrEmpty(fileName) || string.Equals(fileName, currentFileName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var avatarsRootFull = Path.GetFullPath(avatarsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidateFull = Path.GetFullPath(Path.Combine(avatarsDir, fileName));
            if (!candidateFull.StartsWith(avatarsRootFull, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (System.IO.File.Exists(candidateFull))
            {
                try { System.IO.File.Delete(candidateFull); } catch { }
            }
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
    }

    public class ProfileUpdateInput
    {
        public string Username { get; set; } = string.Empty;
        public string? Interests { get; set; }
        public string? EducationalField { get; set; }
        public string? EducationalLevel { get; set; }
        public string? ProfilePictureUrl { get; set; }
    }
}
