using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WebAPI.Data;
using WebAPI.Models;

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

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="MessagesController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych udostępniający tabele wiadomości, róż oraz członków zewnętrznych.</param>
        public MessagesController(ApplicationDbContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Pobiera listę wszystkich ogłoszeń opublikowanych w ramach wskazanej róży różańcowej,
        /// po uprzednim sprawdzeniu czy zalogowany użytkownik ma prawo dostępu do tej grupy.
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej, z której mają zostać pobrane wiadomości.</param>
        /// <returns>Kolekcja wiadomości róży (200), kod 403 przy braku przynależności do grupy lub 404, gdy brak ogłoszeń.</returns>
        [HttpGet("getMessages/{rosaryId}")]
        public async Task<IActionResult> GetMessages(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var messages = await _context.RosaryMessages
                .Where(ur => ur.RosaryId == rosaryId)
                .Select(ur => ur)
                .ToListAsync();

            if (messages.Any())
            {
                return Ok(messages);
            }

            return NotFound("API: nie znaleziono");
        }

        /// <summary>
        /// Tworzy i zapisuje nowe ogłoszenie dla członków wybranej róży różańcowej,
        /// automatycznie ustawiając imię i nazwisko autora z tokenu JWT oraz czas utworzenia w strefie <c>Europe/Warsaw</c>.
        /// </summary>
        /// <param name="request">Dane nowej wiadomości obejmujące identyfikator róży, tytuł oraz treść ogłoszenia.</param>
        /// <returns>Kod 200 po opublikowaniu wiadomości, 400 dla pustych pól, 403 przy braku uprawnień lub 404, gdy róża nie istnieje.</returns>
        [HttpPost("newMessage")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> newMessage([FromBody] NewRosaryMessage request)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, request.RosaryId))
            {
                return Forbid();
            }

            if (!await _context.Rosary.AnyAsync(rosary => rosary.Id == request.RosaryId))
            {
                return NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.MessageTitle) || string.IsNullOrWhiteSpace(request.MessageBody))
            {
                return BadRequest("Tytuł i treść wiadomości są wymagane.");
            }

            _context.RosaryMessages.Add(new RosaryMessages
            {
                RosaryId = request.RosaryId,
                MessageTitle = request.MessageTitle,
                MessageBody = request.MessageBody,
                AuthorName = User.Identity?.Name ?? "Użytkownik",
                CreatedAt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, MessageTimeZone)
            });

            await _context.SaveChangesAsync();
            return Ok();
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
