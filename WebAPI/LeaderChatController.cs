using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WebAPI.Data;
using WebAPI.Models;
using WebAPI.Services;

namespace WebAPI
{
    /// <summary>
    /// Kontroler obsługujący wspólny czat dla administratorów (rola 0) oraz zelatorów głównych (rola 1).
    /// Zapewnia pobieranie historii rozmowy, przyrostowe odświeżanie (polling), wysyłanie wiadomości wraz z powiadomieniami push FCM oraz moderację (usuwanie).
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Roles = "0,1")]
    public class LeaderChatController : ControllerBase
    {
        private static readonly TimeZoneInfo ChatTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        private const int MaxMessageLength = 2000;
        private readonly ApplicationDbContext _context;
        private readonly PushNotificationService _pushService;

        public LeaderChatController(ApplicationDbContext context, PushNotificationService pushService)
        {
            _context = context;
            _pushService = pushService;
        }

        /// <summary>
        /// Pobiera wiadomości czatu zelatorów głównych i administratorów posortowane chronologicznie (od najstarszej do najnowszej).
        /// Gdy podano <paramref name="afterId"/> większe od 0, zwraca wyłącznie nowsze wiadomości.
        /// </summary>
        [HttpGet("messages")]
        public async Task<IActionResult> GetMessages([FromQuery] int afterId = 0, [FromQuery] int limit = 100)
        {
            int safeLimit = Math.Clamp(limit, 1, 200);

            if (afterId > 0)
            {
                var newer = await _context.LeaderChatMessages
                    .AsNoTracking()
                    .Where(m => m.Id > afterId)
                    .OrderBy(m => m.Id)
                    .Take(safeLimit)
                    .ToListAsync();

                return Ok(newer);
            }

            var latest = await _context.LeaderChatMessages
                .AsNoTracking()
                .OrderByDescending(m => m.Id)
                .Take(safeLimit)
                .ToListAsync();

            latest.Reverse();
            return Ok(latest);
        }

        /// <summary>
        /// Zapisuje nową wiadomość na czacie zelatorów głównych i administratorów oraz wysyła w tle powiadomienie push FCM
        /// do pozostałych administratorów i zelatorów głównych.
        /// </summary>
        [HttpPost("send")]
        public async Task<IActionResult> SendMessage([FromBody] SendLeaderChatMessageRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            string body = request?.MessageBody?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(body))
            {
                return BadRequest("Treść wiadomości nie może być pusta.");
            }

            if (body.Length > MaxMessageLength)
            {
                return BadRequest($"Wiadomość może mieć maksymalnie {MaxMessageLength} znaków.");
            }

            var author = await _context.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.Id, u.Name, u.Surname, u.Role, u.Parish })
                .SingleOrDefaultAsync();

            if (author == null || (author.Role != 0 && author.Role != 1))
            {
                return Forbid();
            }

            string authorName = $"{author.Name} {author.Surname}".Trim();
            if (string.IsNullOrWhiteSpace(authorName))
            {
                authorName = User.Identity?.Name ?? "Użytkownik";
            }

            string? parishName = null;
            if (author.Role == 1 && author.Parish.HasValue && author.Parish.Value > 0)
            {
                parishName = await _context.Parishes
                    .AsNoTracking()
                    .Where(p => p.Id == author.Parish.Value)
                    .Select(p => p.Name)
                    .FirstOrDefaultAsync();
            }

            var message = new LeaderChatMessage
            {
                AuthorUserId = author.Id,
                AuthorName = authorName,
                AuthorRole = author.Role,
                ParishName = parishName,
                MessageBody = body,
                CreatedAt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, ChatTimeZone)
            };

            _context.LeaderChatMessages.Add(message);
            await _context.SaveChangesAsync();

            _ = Task.Run(() => _pushService.SendLeaderChatMessageAsync(
                message.Id,
                message.AuthorName,
                message.MessageBody,
                author.Id));

            return Ok(message);
        }

        /// <summary>
        /// Usuwa wskazaną wiadomość z czatu. Dozwolone wyłącznie dla administratora (rola 0) lub autora danej wiadomości.
        /// </summary>
        [HttpDelete("messages/{messageId}")]
        public async Task<IActionResult> DeleteMessage(int messageId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var message = await _context.LeaderChatMessages.FindAsync(messageId);
            if (message == null)
            {
                return NotFound("Nie znaleziono wskazanej wiadomości.");
            }

            bool isAdmin = User.IsInRole("0");
            if (!isAdmin && message.AuthorUserId != userId)
            {
                return Forbid();
            }

            _context.LeaderChatMessages.Remove(message);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Wiadomość została usunięta." });
        }

        public sealed record SendLeaderChatMessageRequest(string MessageBody);
    }
}
