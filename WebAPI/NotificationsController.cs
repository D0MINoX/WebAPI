using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WebAPI.Data;
using WebAPI.Models;

namespace WebAPI
{
    /// <summary>
    /// Kontroler zarządzający rejestracją i wyrejestrowywaniem tokenów urządzeń FCM dla powiadomień push.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class NotificationsController : ControllerBase
    {
        private readonly ApplicationDbContext _context;

        public NotificationsController(ApplicationDbContext context)
        {
            _context = context;
        }

        public class DeviceTokenRequest
        {
            public string Token { get; set; } = string.Empty;
            public string? Platform { get; set; }
        }

        /// <summary>
        /// Rejestruje lub aktualizuje token FCM urządzenia dla aktualnie zalogowanego użytkownika.
        /// Jeśli token był wcześniej przypisany do innego konta na tym samym telefonie, przepina go na bieżącego użytkownika.
        /// </summary>
        [HttpPost("register-token")]
        public async Task<IActionResult> RegisterToken([FromBody] DeviceTokenRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            string token = request?.Token?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(token) || token.Length > 512)
            {
                return BadRequest("Nieprawidłowy token urządzenia.");
            }

            string platform = string.IsNullOrWhiteSpace(request?.Platform)
                ? "Unknown"
                : request.Platform.Trim();
            if (platform.Length > 32)
            {
                platform = platform.Substring(0, 32);
            }

            var existing = await _context.UserDeviceTokens
                .FirstOrDefaultAsync(t => t.Token == token);

            if (existing != null)
            {
                existing.UserId = userId;
                existing.Platform = platform;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                _context.UserDeviceTokens.Add(new UserDeviceToken
                {
                    UserId = userId,
                    Token = token,
                    Platform = platform,
                    UpdatedAt = DateTime.UtcNow
                });
            }

            await _context.SaveChangesAsync();
            return Ok(new { registered = true });
        }

        /// <summary>
        /// Usuwa token FCM urządzenia bieżącego użytkownika (wywoływane przy wylogowaniu).
        /// </summary>
        [HttpPost("unregister-token")]
        public async Task<IActionResult> UnregisterToken([FromBody] DeviceTokenRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            string token = request?.Token?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(token))
            {
                return Ok(new { unregistered = false });
            }

            var existing = await _context.UserDeviceTokens
                .FirstOrDefaultAsync(t => t.Token == token && t.UserId == userId);

            if (existing != null)
            {
                _context.UserDeviceTokens.Remove(existing);
                await _context.SaveChangesAsync();
                return Ok(new { unregistered = true });
            }

            return Ok(new { unregistered = false });
        }
    }
}
