using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebAPI.Data;
using WebAPI.Models;

namespace WebAPI.Controllers
{
    /// <summary>
    /// Kontroler obsługujący system zgłaszania problemów technicznych z poziomu aplikacji mobilnej
    /// oraz panel przeglądania i zmiany statusów zgłoszeń przez głównego administratora (<c>Role == 0</c>).
    /// </summary>
    [ApiController]
    [Authorize(Roles = "0")]
    [Route("api/[controller]")]
    public class ErrorController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="ErrorController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych umożliwiający zapis i odczyt zgłoszeń w tabeli <c>ErrorReports</c>.</param>
        /// <param name="configuration">Konfiguracja aplikacji ASP.NET Core.</param>
        public ErrorController(ApplicationDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        /// <summary>
        /// Przyjmuje nowe zgłoszenie błędu od użytkownika (również niezalogowanego),
        /// nadaje mu początkowy status „Nowe” oraz znacznik czasu UTC i zapisuje je w bazie danych.
        /// </summary>
        /// <param name="errorReport">Obiekt zgłoszenia zawierający treść opisu błędu oraz opcjonalny numer telefonu kontaktowego.</param>
        /// <returns>Potwierdzenie przyjęcia zgłoszenia (200) lub kod 400, gdy opis błędu jest pusty.</returns>
        [AllowAnonymous]
        [HttpPost("submit")]
        public async Task<IActionResult> SubmitError([FromBody] ErrorReport errorReport)
        {
            if (string.IsNullOrWhiteSpace(errorReport.ErrorMessage))
            {
                return BadRequest("Opis błędu jest wymagany.");
            }

            errorReport.CreatedAt = DateTime.UtcNow;
            errorReport.Status = "Nowe";

            await _context.ErrorReports.AddAsync(errorReport);
            await _context.SaveChangesAsync();

            return Ok("Twoje zgłoszenie zostało przyjęte.");
        }

        /// <summary>
        /// Pobiera pełną listę wszystkich zgłoszeń błędów posortowaną malejąco według daty utworzenia
        /// na potrzeby tabeli administracyjnej w aplikacji.
        /// </summary>
        /// <returns>Kolekcja wszystkich zgłoszeń błędów wraz z ich statusem i datami (200).</returns>
        [HttpGet("all")]
        public async Task<IActionResult> GetAllErrors()
        {
            var errors = await _context.ErrorReports
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new
                {
                    e.Id,
                    e.UserPhone,
                    e.ErrorMessage,
                    e.Status,
                    e.CreatedAt,
                    e.UpdatedAt
                })
                .ToListAsync();

            return Ok(errors);
        }

        /// <summary>
        /// Pobiera szczegółowe dane pojedynczego zgłoszenia błędu na podstawie jego unikalnego identyfikatora.
        /// </summary>
        /// <param name="id">Identyfikator poszukiwanego zgłoszenia w tabeli <c>ErrorReports</c>.</param>
        /// <returns>Dane zgłoszenia błędu (200) lub kod 404, jeżeli zgłoszenie o podanym ID nie istnieje.</returns>
        [HttpGet("details/{id}")]
        public async Task<IActionResult> GetErrorDetails(int id)
        {
            var error = await _context.ErrorReports
                .Where(e => e.Id == id)
                .Select(e => new
                {
                    e.Id,
                    e.UserPhone,
                    e.ErrorMessage,
                    e.Status,
                    e.CreatedAt,
                    e.UpdatedAt
                })
                .FirstOrDefaultAsync();

            if (error == null)
            {
                return NotFound("Nie znaleziono zgłoszenia o podanym ID.");
            }

            return Ok(error);
        }

        /// <summary>
        /// Aktualizuje status obsługi wskazanego zgłoszenia błędu i zapisuje datę modyfikacji w UTC.
        /// </summary>
        /// <param name="id">Identyfikator modyfikowanego zgłoszenia błędu.</param>
        /// <param name="status">Nowa wartość statusu — dozwolone wartości to: „Nowe”, „Odebrane” lub „Zamknięte”.</param>
        /// <returns>Komunikat potwierdzający zmianę statusu (200), kod 400 dla niedozwolonego statusu lub 404, gdy brak zgłoszenia.</returns>
        [HttpPut("update-status/{id}")]
        public async Task<IActionResult> UpdateErrorStatus(int id, [FromQuery] string status)
        {
            if (string.IsNullOrWhiteSpace(status) || !new[] { "Nowe", "Odebrane", "Zamknięte" }.Contains(status))
            {
                return BadRequest("Nieprawidłowy status. Prawidłowe wartości to: 'Nowe', 'Odebrane', 'Zamknięte'.");
            }

            var error = await _context.ErrorReports.FindAsync(id);
            if (error == null)
            {
                return NotFound("Nie znaleziono zgłoszenia o podanym ID.");
            }

            error.Status = status;
            error.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok($"Status zgłoszenia o ID {id} został zaktualizowany do '{status}'.");
        }
    }
}
