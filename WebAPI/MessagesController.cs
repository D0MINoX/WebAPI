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
    /// Kontroler obsługujący komunikację wewnątrz róż różańcowych — pobieranie i publikowanie ogłoszeń
    /// oraz udostępnianie zewnętrznych numerów telefonów uprawnionym zelatorom i administratorom.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class MessagesController : ControllerBase
    {
        private static readonly TimeZoneInfo MessageTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        private readonly ApplicationDbContext _context;
        private readonly PushNotificationService _pushService;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="MessagesController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych udostępniający tabele wiadomości, róż oraz członków zewnętrznych.</param>
        /// <param name="pushService">Serwis wysyłki powiadomień push FCM dla członków róży.</param>
        public MessagesController(ApplicationDbContext context, PushNotificationService pushService)
        {
            _context = context;
            _pushService = pushService;
        }

        /// <summary>
        /// Pobiera posortowaną chronologicznie listę wszystkich ogłoszeń opublikowanych w ramach wskazanej róży różańcowej,
        /// po uprzednim sprawdzeniu czy zalogowany użytkownik ma prawo dostępu do tej grupy.
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej, z której mają zostać pobrane wiadomości.</param>
        /// <returns>Kolekcja wiadomości róży (200 — także pusta lista przy braku ogłoszeń) lub kod 403 przy braku przynależności do grupy.</returns>
        [HttpGet("getMessages/{rosaryId}")]
        public async Task<IActionResult> GetMessages(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var messages = await _context.RosaryMessages
                .Where(ur => ur.RosaryId == rosaryId)
                .OrderBy(ur => ur.CreatedAt)
                .ToListAsync();

            return Ok(messages);
        }

        /// <summary>
        /// Tworzy i zapisuje nowe ogłoszenie dla członków wybranej róży różańcowej,
        /// weryfikując rolę użytkownika (zelator lub wyżej), uprawnienie <c>canSendSMS</c> oraz dostęp do docelowej róży.
        /// Automatycznie ustawia imię i nazwisko autora z tokenu JWT oraz czas utworzenia w strefie <c>Europe/Warsaw</c>.
        /// </summary>
        /// <param name="request">Dane nowej wiadomości obejmujące identyfikator róży, tytuł oraz treść ogłoszenia.</param>
        /// <returns>Kod 200 po opublikowaniu wiadomości, 400 dla pustych pól, 401 bez identyfikatora użytkownika, 403 przy braku uprawnień lub 404, gdy róża nie istnieje.</returns>
        [HttpPost("newMessage")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> newMessage([FromBody] NewRosaryMessage request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (!await _context.Users.AnyAsync(user => user.Id == userId && user.canSendSMS))
            {
                return Forbid();
            }

            if (!await RosaryAccess.CanAccessAsync(_context, User, request.RosaryId))
            {
                return Forbid();
            }

            string? rosaryName = await _context.Rosary
                .Where(rosary => rosary.Id == request.RosaryId)
                .Select(rosary => rosary.Name)
                .FirstOrDefaultAsync();

            if (rosaryName == null)
            {
                return NotFound("Nie znaleziono wskazanej róży różańcowej.");
            }

            if (string.IsNullOrWhiteSpace(request.MessageTitle) || string.IsNullOrWhiteSpace(request.MessageBody))
            {
                return BadRequest("Tytuł i treść wiadomości są wymagane.");
            }

            string trimmedTitle = request.MessageTitle.Trim();
            _context.RosaryMessages.Add(new RosaryMessages
            {
                RosaryId = request.RosaryId,
                MessageTitle = trimmedTitle,
                MessageBody = request.MessageBody.Trim(),
                AuthorName = User.Identity?.Name ?? "Użytkownik",
                CreatedAt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, MessageTimeZone)
            });

            await _context.SaveChangesAsync();

            _ = Task.Run(() => _pushService.SendNewRosaryMessageAsync(
                request.RosaryId,
                rosaryName,
                trimmedTitle,
                userId));

            return Ok();
        }

        /// <summary>
        /// Usuwa wskazane ogłoszenie róży różańcowej przez uprawnionego lidera (administratora, głównego zelatora lub zelatora z dostępem do tej róży).
        /// Zapewnia podstawową moderację treści publikowanych w grupie.
        /// </summary>
        /// <param name="messageId">Identyfikator ogłoszenia przeznaczonego do usunięcia.</param>
        /// <returns>Komunikat potwierdzający usunięcie (200), kod 401/403 przy braku uprawnień lub 404, gdy ogłoszenie nie istnieje.</returns>
        [HttpDelete("deleteMessage/{messageId}")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> DeleteMessage(int messageId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var message = await _context.RosaryMessages.FindAsync(messageId);
            if (message == null)
            {
                return NotFound("Nie znaleziono wskazanego ogłoszenia.");
            }

            if (!await RosaryAccess.CanAccessAsync(_context, User, message.RosaryId))
            {
                return Forbid();
            }

            bool isAdminOrMain = User.IsInRole("0") || User.IsInRole("1");
            if (!isAdminOrMain && !await _context.Users.AnyAsync(user => user.Id == userId && user.canSendSMS))
            {
                return Forbid();
            }

            _context.RosaryMessages.Remove(message);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Ogłoszenie zostało usunięte." });
        }

        /// <summary>
        /// Pobiera samą listę numerów telefonów zewnętrznych członków wskazanej róży różańcowej
        /// na potrzeby otwarcia natywnego kompozytora wiadomości SMS na urządzeniu uprawnionego zelatora/administratora.
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej, dla której pobierane są numery odbiorców SMS.</param>
        /// <returns>Lista ciągów znaków z numerami telefonów (200), kod 401 bez autoryzacji lub 403 przy braku dostępu do SMS/róży.</returns>
        [HttpGet("GetExternalNumbers/{rosaryId}")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> getExternalNumbers(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (!await _context.Users.AnyAsync(user => user.Id == userId && user.canSendSMS))
            {
                return Forbid();
            }

            var phoneNumbers = await _context.ExternalMembers
                .Where(ur => ur.RosaryId == rosaryId)
                .Select(ur => ur.PhoneNumber)
                .ToListAsync();

            return Ok(phoneNumbers);
        }

        /// <summary>
        /// Pobiera pełne rekordy wszystkich zewnętrznych członków (imię, nazwisko, telefon, data dodania)
        /// przypisanych do danej róży różańcowej na potrzeby tabeli zarządzania w panelu administracyjnym.
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej.</param>
        /// <returns>Lista encji <see cref="ExternalMember"/> (200) lub kod 403 przy braku dostępu do wskazanej róży.</returns>
        [HttpGet("GetAdminExternalNumbers/{rosaryId}")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> getAdminExternalNumbers(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var phoneNumbers = await _context.ExternalMembers
                .Where(ur => ur.RosaryId == rosaryId)
                .ToListAsync();

            return Ok(phoneNumbers);
        }

        /// <summary>
        /// Rekord transportowy (DTO) przenoszący dane nowego ogłoszenia publikowanego w róży różańcowej.
        /// </summary>
        /// <param name="RosaryId">Identyfikator docelowej róży różańcowej.</param>
        /// <param name="MessageTitle">Tytuł (nagłówek) ogłoszenia.</param>
        /// <param name="MessageBody">Pełna treść ogłoszenia.</param>
        public sealed record NewRosaryMessage(int RosaryId, string MessageTitle, string MessageBody);
    }
}
