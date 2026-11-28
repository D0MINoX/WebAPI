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
        /// Pobiera listę zatwierdzonych róż różańcowych (<c>isAuthorized == true</c>), do których należy wskazany użytkownik.
        /// Dostęp mają wyłącznie sam właściciel konta oraz główni administratorzy (role 0 i 1).
        /// </summary>
        /// <param name="userId">Identyfikator użytkownika, którego grupy różańcowe mają zostać zwrócone.</param>
        /// <returns>Lista róż użytkownika z polami <c>Id</c> i <c>Name</c> (200), kod 401/403 przy braku uprawnień lub 404, gdy brak róż.</returns>
        [HttpGet("user/{userId}/rosaries")]
        public async Task<ActionResult<IEnumerable<string>>> GetUserRosaryNames(int userId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int actorId))
            {
                return Unauthorized();
            }

            if (userId != actorId && !User.IsInRole("0") && !User.IsInRole("1"))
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

            if (names == null || !names.Any())
            {
                return NotFound();
            }

            return Ok(names);
        }

        /// <summary>
        /// Pobiera listę wszystkich róż różańcowych działających w obrębie wskazanej parafii,
        /// wyświetlaną użytkownikowi podczas wyboru grupy, do której chce dołączyć.
        /// </summary>
        /// <param name="parishId">Identyfikator wybranej parafii w tabeli <c>Parishes</c>.</param>
        /// <returns>Kolekcja róż należących do danej parafii wraz z ich identyfikatorami i nazwami (200).</returns>
        [HttpGet("available-rosaries/{parishId}")]
        public async Task<IActionResult> GetAvailableRosaries(int parishId)
        {
            var result = await _context.Rosary
                .Where(r => r.ParishValue == parishId)
                .Select(r => new
                {
                    Id = r.Id,
                    Name = r.Name
                })
                .ToListAsync();

            return Ok(result);
        }

        /// <summary>
        /// Pobiera pełną listę wszystkich róż różańcowych zarejestrowanych w systemie niezależnie od parafii.
        /// </summary>
        /// <returns>Kolekcja wszystkich róż różańcowych (200) lub kod 404, jeżeli nie utworzono jeszcze żadnej róży.</returns>
        [HttpGet("rosaries")]
        public async Task<ActionResult<IEnumerable<object>>> GetAllRosaryNames()
        {
            var names = await _context.Rosary
                .Select(ur => new
                {
                    Id = ur.Id,
                    Name = ur.Name
                })
                .ToListAsync();

            if (names == null || !names.Any())
            {
                return NotFound();
            }

            return Ok(names);
        }

        /// <summary>
        /// Rejestruje zgłoszenie chęci dołączenia zalogowanego użytkownika do wybranej róży różańcowej.
        /// Nowe powiązanie w tabeli <c>UsersRosary</c> oczekuje na zatwierdzenie przez zelatora lub administratora.
        /// </summary>
        /// <param name="request">Obiekt żądania zawierający identyfikator użytkownika (<c>UserId</c>) oraz identyfikator wybranej róży (<c>RosaryId</c>).</param>
        /// <returns>Komunikat potwierdzający zapis zgłoszenia (200), kod 400 przy duplikacie, 403 dla cudzego ID lub 404, gdy róża nie istnieje.</returns>
        [HttpPost("JoinRosary")]
        public async Task<ActionResult<IEnumerable<bool>>> JoinRosary([FromBody] RosaryJoinRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (request.UserId != userId)
            {
                return Forbid();
            }

            if (!await _context.Rosary.AnyAsync(r => r.Id == request.RosaryId))
            {
                return NotFound("Nie znaleziono róży.");
            }

            if (await _context.UsersRosary.AnyAsync(u => u.RosaryId == request.RosaryId && u.UserId == userId))
            {
                return BadRequest("użytkownik już został wpisany do tej róży");
            }

            var newRosaryConn = new UsersRosary
            {
                UserId = userId,
                RosaryId = request.RosaryId
            };

            _context.UsersRosary.Add(newRosaryConn);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Dodano użytkownika do róży" });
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
