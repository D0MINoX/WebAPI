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

        public class UpdateParishIntentionsRequest
        {
            public string? Content { get; set; }
            public int? Month { get; set; }
        }

        private static int GetCurrentPolishMonth()
        {
            foreach (var tzId in new[] { "Europe/Warsaw", "Central European Standard Time" })
            {
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
                    return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Month;
                }
                catch (TimeZoneNotFoundException)
                {
                }
                catch (InvalidTimeZoneException)
                {
                }
            }

            return DateTime.UtcNow.Month;
        }

        private static bool TryResolveMonth(int? requestedMonth, out int resolvedMonth)
        {
            if (!requestedMonth.HasValue)
            {
                resolvedMonth = GetCurrentPolishMonth();
                return true;
            }

            if (requestedMonth.Value < 1 || requestedMonth.Value > 12)
            {
                resolvedMonth = 0;
                return false;
            }

            resolvedMonth = requestedMonth.Value;
            return true;
        }

        /// <summary>
        /// Pobiera treść intencji parafialnych (HTML) dla wskazanej parafii i wybranego miesiąca (1–12).
        /// Gdy parametr <paramref name="month"/> nie jest podany, API automatycznie zwraca intencję dla bieżącego miesiąca.
        /// Administrator może odczytać dowolną parafię, pozostali użytkownicy wyłącznie własną przypisaną parafię.
        /// </summary>
        [Authorize]
        [HttpGet("intentions/{parishId}")]
        public async Task<IActionResult> GetParishIntentions(int parishId, [FromQuery] int? month = null)
        {
            if (!TryResolveMonth(month, out int resolvedMonth))
            {
                return BadRequest("Nieprawidłowy miesiąc (dozwolone wartości 1–12).");
            }

            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            bool isAdmin = User.IsInRole("0");
            if (!isAdmin)
            {
                var actorParish = await _context.Users
                    .Where(u => u.Id == actorId)
                    .Select(u => u.Parish)
                    .FirstOrDefaultAsync();

                if (actorParish == null || actorParish.Value != parishId)
                {
                    return Forbid();
                }
            }

            var parish = await _context.Parishes
                .AsNoTracking()
                .Where(p => p.Id == parishId)
                .Select(p => new { p.Id, p.Name })
                .FirstOrDefaultAsync();

            if (parish == null)
            {
                return NotFound("Nie znaleziono parafii.");
            }

            var intention = await _context.ParishIntentions
                .AsNoTracking()
                .Where(pi => pi.ParishId == parishId && pi.Month == resolvedMonth)
                .Select(pi => pi.Content)
                .FirstOrDefaultAsync();

            return Ok(new
            {
                ParishId = parish.Id,
                ParishName = parish.Name,
                Month = resolvedMonth,
                Content = intention ?? string.Empty
            });
        }

        /// <summary>
        /// Zapisuje treść intencji parafialnych (HTML) dla wskazanej parafii i miesiąca (1–12).
        /// Dostępne wyłącznie dla administratora (dowolna parafia) oraz głównego zelatora (wyłącznie własna parafia).
        /// </summary>
        [Authorize(Roles = "0,1")]
        [HttpPut("intentions/{parishId}")]
        public async Task<IActionResult> UpdateParishIntentions(
            int parishId,
            [FromBody] UpdateParishIntentionsRequest request,
            [FromQuery] int? month = null)
        {
            if (!TryResolveMonth(month ?? request?.Month, out int resolvedMonth))
            {
                return BadRequest("Nieprawidłowy miesiąc (dozwolone wartości 1–12).");
            }

            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            bool isAdmin = User.IsInRole("0");
            if (!isAdmin)
            {
                var actorParish = await _context.Users
                    .Where(u => u.Id == actorId)
                    .Select(u => u.Parish)
                    .FirstOrDefaultAsync();

                if (actorParish == null || actorParish.Value != parishId)
                {
                    return Forbid();
                }
            }

            var parish = await _context.Parishes.FirstOrDefaultAsync(p => p.Id == parishId);
            if (parish == null)
            {
                return NotFound("Nie znaleziono parafii.");
            }

            string normalized = request?.Content?.Trim() ?? string.Empty;
            if (normalized == "<p><br></p>")
            {
                normalized = string.Empty;
            }

            var entry = await _context.ParishIntentions
                .FirstOrDefaultAsync(pi => pi.ParishId == parishId && pi.Month == resolvedMonth);

            if (entry == null)
            {
                entry = new WebAPI.Models.ParishIntention
                {
                    ParishId = parishId,
                    Month = resolvedMonth,
                    Content = normalized,
                    UpdatedAt = DateTime.UtcNow
                };
                _context.ParishIntentions.Add(entry);
            }
            else
            {
                entry.Content = normalized;
                entry.UpdatedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();

            return Ok(new
            {
                ParishId = parish.Id,
                ParishName = parish.Name,
                Month = resolvedMonth,
                Content = entry.Content
            });
        }

        /// <summary>
        /// Pobiera treść intencji papieskich (HTML) dla wskazanego miesiąca (1–12).
        /// Gdy parametr <paramref name="month"/> nie jest podany, API automatycznie zwraca intencję dla bieżącego miesiąca.
        /// </summary>
        [AllowAnonymous]
        [HttpGet("papal-intentions")]
        public async Task<IActionResult> GetPapalIntentions([FromQuery] int? month = null)
        {
            if (!TryResolveMonth(month, out int resolvedMonth))
            {
                return BadRequest("Nieprawidłowy miesiąc (dozwolone wartości 1–12).");
            }

            var entry = await _context.PapalIntentions
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == resolvedMonth);

            return Ok(new
            {
                Month = resolvedMonth,
                Content = entry?.Content ?? string.Empty
            });
        }

        /// <summary>
        /// Zapisuje treść intencji papieskich (HTML) dla wskazanego miesiąca (1–12). Dostępne wyłącznie dla administratora (rola 0).
        /// </summary>
        [Authorize(Roles = "0")]
        [HttpPut("papal-intentions")]
        public async Task<IActionResult> UpdatePapalIntentions(
            [FromBody] UpdateParishIntentionsRequest request,
            [FromQuery] int? month = null)
        {
            if (!TryResolveMonth(month ?? request?.Month, out int resolvedMonth))
            {
                return BadRequest("Nieprawidłowy miesiąc (dozwolone wartości 1–12).");
            }

            string normalized = request?.Content?.Trim() ?? string.Empty;
            if (normalized == "<p><br></p>")
            {
                normalized = string.Empty;
            }

            var entry = await _context.PapalIntentions.FirstOrDefaultAsync(p => p.Id == resolvedMonth);
            if (entry == null)
            {
                entry = new WebAPI.Models.PapalIntention
                {
                    Id = resolvedMonth,
                    Content = normalized,
                    UpdatedAt = DateTime.UtcNow
                };
                _context.PapalIntentions.Add(entry);
            }
            else
            {
                entry.Content = normalized;
                entry.UpdatedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();

            return Ok(new
            {
                Month = resolvedMonth,
                Content = entry.Content
            });
        }
    }
}
