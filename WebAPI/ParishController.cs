using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebAPI.Data;

namespace WebAPI
{
    /// <summary>
    /// Kontroler odpowiadający za udostępnianie listy parafii podczas rejestracji i dołączania do róż
    /// oraz sprawdzanie parafii przypisanej do konkretnego konta użytkownika.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class ParishController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="ParishController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych udostępniający tabele parafii i użytkowników.</param>
        /// <param name="configuration">Konfiguracja aplikacji ASP.NET Core.</param>
        public ParishController(ApplicationDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        /// <summary>
        /// Pobiera pełną listę wszystkich parafii zarejestrowanych w systemie (identyfikator oraz nazwa).
        /// Endpoint jest publiczny, aby umożliwić wybór parafii już na ekranie rejestracji nowego konta.
        /// </summary>
        /// <returns>Lista parafii w formacie JSON (200) lub kod 404, gdy w bazie nie ma jeszcze żadnej parafii.</returns>
        [AllowAnonymous]
        [HttpGet("getAllParish")]
        public async Task<IActionResult> GetParish()
        {
            var parish = await _context.Parishes
                .Select(ur => new
                {
                    Id = ur.Id,
                    Name = ur.Name
                })
                .ToListAsync();

            if (parish == null || !parish.Any())
            {
                return NotFound("Nie znaleziono parafii");
            }

            return Ok(parish);
        }

        /// <summary>
        /// Zwraca identyfikator oraz nazwę parafii powiązanej z kontem wskazanego użytkownika.
        /// Jeżeli użytkownik nie wybrał parafii, zwraca bezpieczny obiekt zastępczy z <c>Id = -1</c>.
        /// </summary>
        /// <param name="UserId">Identyfikator użytkownika w tabeli <c>Users</c>.</param>
        /// <returns>Obiekt z identyfikatorem i nazwą parafii (200) lub kod 404, gdy użytkownik o podanym ID nie istnieje.</returns>
        [AllowAnonymous]
        [HttpGet("getUserParish/{UserId}")]
        public async Task<IActionResult> GetUserParish(int UserId)
        {
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == UserId);
            if (user == null)
            {
                return NotFound("Nie znaleziono użytkownika");
            }

            if (user.Parish == null)
            {
                return Ok(new { Id = -1, Name = "Brak przypisanej parafii" });
            }

            var parish = await _context.Parishes
                .Where(p => p.Id == user.Parish)
                .Select(ur => new
                {
                    Id = ur.Id,
                    Name = ur.Name
                })
                .FirstOrDefaultAsync();

            if (parish == null)
            {
                return Ok(new { Id = -1, Name = "Brak przypisanej parafii" });
            }

            return Ok(parish);
        }
    }
}
