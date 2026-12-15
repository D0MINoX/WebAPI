using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WebAPI.Data;
using WebAPI.Models;

namespace WebAPI
{
    /// <summary>
    /// Kontroler obsługujący przeglądanie róż różańcowych (wszystkich, parafialnych oraz własnych)
    /// i wysyłanie próśb o dołączenie użytkownika do wybranej róży.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class RosariesController : ControllerBase
    {
        private const int MaxRosaryMembers = 20;
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="RosariesController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych Entity Framework Core.</param>
        /// <param name="configuration">Konfiguracja aplikacji ASP.NET Core.</param>
        public RosariesController(ApplicationDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        /// <summary>
        /// Sprawdza, czy zalogowany użytkownik ma prawo odczytywać powiązania róż wskazanego użytkownika
        /// (właściciel konta, administrator z rolą 0 lub moderator parafialny z rolą 1 dla użytkownika z tej samej parafii).
        /// </summary>
        private async Task<bool> CanInspectUserRosariesAsync(int actorId, int targetUserId)
        {
            if (targetUserId == actorId || User.IsInRole("0"))
            {
                return true;
            }

            if (!User.IsInRole("1"))
            {
                return false;
            }

            int? actorParish = await _context.Users
                .Where(u => u.Id == actorId)
                .Select(u => u.Parish)
                .SingleOrDefaultAsync();

            if (!actorParish.HasValue)
            {
                return false;
            }

            return await _context.Users.AnyAsync(u => u.Id == targetUserId && u.Parish == actorParish.Value);
        }

        /// <summary>
        /// Pobiera listę zatwierdzonych róż różańcowych (<c>isAuthorized == true</c>), do których należy wskazany użytkownik.
        /// Dostęp mają sam właściciel konta, administrator (rola 0) oraz główny zelator w obrębie własnej parafii (rola 1).
        /// </summary>
        /// <param name="userId">Identyfikator użytkownika, którego grupy różańcowe mają zostać zwrócone.</param>
        /// <returns>Lista zatwierdzonych róż użytkownika z polami <c>Id</c> i <c>Name</c> (200 — także pusta kolekcja) lub kod 401/403 przy braku uprawnień.</returns>
        [HttpGet("user/{userId}/rosaries")]
        public async Task<ActionResult<IEnumerable<object>>> GetUserRosaryNames(int userId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            if (!await CanInspectUserRosariesAsync(actorId, userId))
            {
                return Forbid();
            }

            var names = await _context.UsersRosary
                .Include(ur => ur.Rosary)
                .Where(ur => ur.UserId == userId && ur.isAuthorized)
                .Select(ur => new
                {
                    Id = ur.RosaryId,
                    Name = ur.Rosary.Name
                })
                .ToListAsync();

            return Ok(names);
        }

        /// <summary>
        /// Pobiera listę róż różańcowych, w których zgłoszenie wskazanego użytkownika oczekuje jeszcze na akceptację zelatora (<c>isAuthorized == false</c>).
        /// Dostęp mają sam właściciel konta, administrator (rola 0) oraz główny zelator w obrębie własnej parafii (rola 1).
        /// </summary>
        /// <param name="userId">Identyfikator użytkownika, którego oczekujące zgłoszenia mają zostać odczytane.</param>
        /// <returns>Lista oczekujących róż użytkownika z polami <c>Id</c> i <c>Name</c> (200) lub kod 401/403 przy braku uprawnień.</returns>
        [HttpGet("user/{userId}/pending-rosaries")]
        public async Task<ActionResult<IEnumerable<object>>> GetUserPendingRosaries(int userId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            if (!await CanInspectUserRosariesAsync(actorId, userId))
            {
                return Forbid();
            }

            var pending = await _context.UsersRosary
                .Include(ur => ur.Rosary)
                .Where(ur => ur.UserId == userId && !ur.isAuthorized)
                .Select(ur => new
                {
                    Id = ur.RosaryId,
                    Name = ur.Rosary.Name
                })
                .ToListAsync();

            return Ok(pending);
        }

        /// <summary>
        /// Pobiera listę wszystkich róż różańcowych działających w obrębie wskazanej parafii wraz z liczbą zatwierdzonych członków,
        /// informacją o osiągnięciu limitu 20 osób oraz statusem przynależności lub oczekiwania zalogowanego użytkownika.
        /// </summary>
        /// <param name="parishId">Identyfikator wybranej parafii w tabeli <c>Parishes</c>.</param>
        /// <returns>Kolekcja róż należących do danej parafii z polami <c>Id</c>, <c>Name</c>, <c>MemberCount</c>, <c>IsFull</c>, <c>IsPending</c> i <c>IsMember</c> (200).</returns>
        [HttpGet("available-rosaries/{parishId}")]
        public async Task<IActionResult> GetAvailableRosaries(int parishId)
        {
            int? actorId = int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int parsedActorId)
                ? parsedActorId
                : null;

            var rawRosaries = await _context.Rosary
                .Where(r => r.ParishValue == parishId)
                .Select(r => new
                {
                    r.Id,
                    r.Name,
                    MemberCount = _context.UsersRosary.Count(ur => ur.RosaryId == r.Id && ur.isAuthorized && ur.User.Role >= 2)
                        + _context.ExternalMembers.Count(em => em.RosaryId == r.Id),
                    IsPending = actorId.HasValue && _context.UsersRosary.Any(ur => ur.RosaryId == r.Id && ur.UserId == actorId.Value && !ur.isAuthorized),
                    IsMember = actorId.HasValue && _context.UsersRosary.Any(ur => ur.RosaryId == r.Id && ur.UserId == actorId.Value && ur.isAuthorized)
                })
                .ToListAsync();

            var result = rawRosaries
                .Select(r => new
                {
                    r.Id,
                    r.Name,
                    r.MemberCount,
                    IsFull = r.MemberCount >= MaxRosaryMembers,
                    r.IsPending,
                    r.IsMember
                })
                .ToList();

            return Ok(result);
        }

        /// <summary>
        /// Pobiera listę róż różańcowych w zakresie uprawnień zalogowanego użytkownika:
        /// wszystkie róże dla administratora (rola 0), róże własnej parafii dla moderatora parafialnego (rola 1) oraz przypisane róże dla pozostałych ról.
        /// </summary>
        /// <returns>Kolekcja róż różańcowych w zakresie uprawnień użytkownika (200) lub kod 401/404.</returns>
        [HttpGet("rosaries")]
        public async Task<ActionResult<IEnumerable<object>>> GetAllRosaryNames()
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            IQueryable<Rosary> query;
            if (User.IsInRole("0"))
            {
                query = _context.Rosary;
            }
            else if (User.IsInRole("1"))
            {
                int? actorParish = await _context.Users
                    .Where(u => u.Id == actorId)
                    .Select(u => u.Parish)
                    .SingleOrDefaultAsync();

                if (!actorParish.HasValue)
                {
                    return Ok(Array.Empty<object>());
                }

                query = _context.Rosary.Where(r => r.ParishValue == actorParish.Value);
            }
            else
            {
                query = _context.UsersRosary
                    .Where(ur => ur.UserId == actorId && ur.isAuthorized)
                    .Select(ur => ur.Rosary);
            }

            var names = await query
                .Select(ur => new
                {
                    Id = ur.Id,
                    Name = ur.Name,
                    ParishId = ur.ParishValue,
                    ParishName = ur.Parish != null ? ur.Parish.Name : null,
                    ParishCity = ur.Parish != null ? ur.Parish.City : null
                })
                .ToListAsync();

            if (names == null || !names.Any())
            {
                return NotFound();
            }

            return Ok(names);
        }

        /// <summary>
        /// Rejestruje zgłoszenie chęci dołączenia zalogowanego użytkownika do wybranej róży różańcowej,
        /// weryfikując brak duplikatu, wolne miejsca (limit 20 członków) oraz zapisując wybraną parafię w profilu użytkownika.
        /// Nowe powiązanie w tabeli <c>UsersRosary</c> oczekuje na zatwierdzenie przez zelatora lub administratora.
        /// </summary>
        /// <param name="request">Obiekt żądania zawierający identyfikator użytkownika (<c>UserId</c>) oraz identyfikator wybranej róży (<c>RosaryId</c>).</param>
        /// <returns>Komunikat potwierdzający zapis zgłoszenia (200), kod 400 przy duplikacie lub braku wolnych miejsc, 401/403 przy braku uprawnień lub 404, gdy róża nie istnieje.</returns>
        [HttpPost("JoinRosary")]
        public async Task<IActionResult> JoinRosary([FromBody] RosaryJoinRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (request.UserId != userId)
            {
                return Forbid();
            }

            var rosary = await _context.Rosary.FirstOrDefaultAsync(r => r.Id == request.RosaryId);
            if (rosary == null)
            {
                return NotFound("Nie znaleziono róży.");
            }

            var existingMembership = await _context.UsersRosary
                .FirstOrDefaultAsync(u => u.RosaryId == request.RosaryId && u.UserId == userId);
            if (existingMembership != null)
            {
                return BadRequest(existingMembership.isAuthorized
                    ? "Należysz już do tej róży."
                    : "Twoje zgłoszenie o dostęp do komunikatów z tej róży już oczekuje na zatwierdzenie przez Zelatora.");
            }

            int authorizedMembersCount = await _context.UsersRosary
                .CountAsync(ur => ur.RosaryId == request.RosaryId && ur.isAuthorized && ur.User.Role >= 2);
            int externalMembersCount = await _context.ExternalMembers
                .CountAsync(em => em.RosaryId == request.RosaryId);

            if (authorizedMembersCount + externalMembersCount >= MaxRosaryMembers)
            {
                return BadRequest($"Ta róża ma już komplet {MaxRosaryMembers} członków.");
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null)
            {
                return Unauthorized();
            }

            var newRosaryConn = new UsersRosary
            {
                UserId = userId,
                RosaryId = request.RosaryId,
                isAuthorized = false
            };

            user.Parish = rosary.ParishValue;
            _context.UsersRosary.Add(newRosaryConn);
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                return BadRequest("Twoje zgłoszenie o dostęp do komunikatów z tej róży już oczekuje na zatwierdzenie przez Zelatora.");
            }

            return Ok(new { message = "Wysłano zgłoszenie o dostęp do komunikatów z róży." });
        }

        /// <summary>
        /// Pobiera nazwę pojedynczej róży różańcowej na podstawie jej identyfikatora.
        /// </summary>
        /// <param name="RosaryId">Identyfikator róży różańcowej w tabeli <c>Rosary</c>.</param>
        /// <returns>Obiekt zawierający pole <c>Name</c> (200) lub kod 404, gdy róża o podanym ID nie istnieje.</returns>
        [HttpGet("rosary/{RosaryId}/Name")]
        public async Task<IActionResult> RosaryName(int RosaryId)
        {
            var names = await _context.Rosary
                .Where(ur => ur.Id == RosaryId)
                .Select(ur => new
                {
                    Name = ur.Name
                })
                .FirstOrDefaultAsync();

            if (names == null)
            {
                return NotFound();
            }

            return Ok(names);
        }
    }
}
