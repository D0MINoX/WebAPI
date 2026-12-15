using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WebAPI.Data;

namespace WebAPI
{
    /// <summary>
    /// Kontroler odpowiadający za udostępnianie listy parafii podczas rejestracji i wyboru róży
    /// oraz sprawdzanie parafii przypisanej do konta uwierzytelnionego użytkownika.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class ParishController : ControllerBase
    {
        private readonly ApplicationDbContext _context;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="ParishController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych udostępniający tabele parafii i użytkowników.</param>
        public ParishController(ApplicationDbContext context)
        {
            _context = context;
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
                    Name = ur.Name,
                    City = ur.City
                })
                .ToListAsync();

            if (parish == null || !parish.Any())
            {
                return NotFound("Nie znaleziono parafii");
            }

            return Ok(parish);
        }

        /// <summary>
        /// Zwraca identyfikator oraz nazwę parafii powiązanej z kontem zalogowanego użytkownika (lub dowolnego użytkownika dla ról 0–1).
        /// Jeżeli użytkownik nie wybrał parafii, zwraca obiekt zastępczy z <c>Id = -1</c>.
        /// </summary>
        /// <param name="UserId">Identyfikator użytkownika w tabeli <c>Users</c>.</param>
        /// <returns>Obiekt z identyfikatorem i nazwą parafii (200), kod 401 bez autoryzacji, 403 przy próbie odczytu cudzego konta lub 404, gdy użytkownik nie istnieje.</returns>
        [Authorize]
        [HttpGet("getUserParish/{UserId}")]
        public async Task<IActionResult> GetUserParish(int UserId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            bool isAdminOrMainZelator = User.IsInRole("0") || User.IsInRole("1");
            if (!isAdminOrMainZelator && actorId != UserId)
            {
                return Forbid();
            }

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
                    Name = ur.Name,
                    City = ur.City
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
