using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WebAPI.Data;
using WebAPI.Models;

namespace WebAPI
{
    /// <summary>
    /// Kontroler administracyjny REST API systemu „Różańcowy Szlak”.
    /// Odpowiada za zarządzanie parafiami, różami różańcowymi, weryfikacją i uprawnieniami członków,
    /// bazą zewnętrznych numerów telefonów SMS, rejestrem zgód RODO oraz edycją treści rozważań.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class AdminController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AdminController> _logger;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="AdminController"/> z wstrzykniętym kontekstem bazy danych,
        /// konfiguracją aplikacji oraz rejestratorem zdarzeń.
        /// </summary>
        /// <param name="context">Kontekst bazy danych Entity Framework Core udostępniający tabele systemu.</param>
        /// <param name="configuration">Konfiguracja aplikacji ASP.NET Core.</param>
        /// <param name="logger">Rejestrator logów diagnostycznych i błędów dla operacji administracyjnych.</param>
        public AdminController(ApplicationDbContext context, IConfiguration configuration, ILogger<AdminController> logger)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// Buduje zapytanie LINQ filtrujące pulę użytkowników, którymi dany administrator lub zelator może zarządzać
        /// zgodnie z hierarchią ról (0 – SuperAdmin, 1 – Główny Zelator, 2 – Zelator Róży).
        /// </summary>
        /// <param name="actorRole">Numer roli zalogowanego użytkownika wykonującego operację (0, 1 lub 2).</param>
        /// <param name="actorId">Identyfikator zalogowanego użytkownika w tabeli <c>Users</c>.</param>
        /// <returns>Zapytanie <see cref="IQueryable{User}"/> zawierające wyłącznie użytkowników podlegających zarządzaniu.</returns>
        private IQueryable<User> ManagedUsers(int actorRole, int actorId)
        {
            if (actorRole == 0)
            {
                return _context.Users;
            }

            var users = _context.Users.Where(user => user.Role > actorRole);
            if (actorRole == 1)
            {
                return users;
            }

            var ownRosaries = _context.UsersRosary
                .Where(membership => membership.UserId == actorId && membership.isAuthorized)
                .Select(membership => membership.RosaryId);

            return users.Where(user => user.UserRosaries.Any(membership => ownRosaries.Contains(membership.RosaryId)));
        }

        /// <summary>
        /// Odczytuje i parsuje rolę oraz identyfikator aktualnie uwierzytelnionego użytkownika
        /// na podstawie oświadczeń (<see cref="ClaimTypes.Role"/> i <see cref="ClaimTypes.NameIdentifier"/>) z tokenu JWT.
        /// </summary>
        /// <param name="role">Zwracany parametr wyjściowy z numerem roli zalogowanego użytkownika.</param>
        /// <param name="id">Zwracany parametr wyjściowy z identyfikatorem zalogowanego użytkownika.</param>
        /// <returns>Wartość <c>true</c>, gdy oba oświadczenia istnieją i są poprawnymi liczbami całkowitymi; w przeciwnym razie <c>false</c>.</returns>
        private bool TryGetActor(out int role, out int id)
        {
            bool hasRole = int.TryParse(User.FindFirstValue(ClaimTypes.Role), out role);
            bool hasId = int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out id);
            return hasRole && hasId;
        }

        /// <summary>
        /// Pobiera listę zwykłych członków (rola większa niż 2) przypisanych do wskazanej róży różańcowej
        /// wraz z informacją, czy ich zgłoszenie zostało już zatwierdzone przez zelatora.
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej, której lista członków ma zostać pobrana.</param>
        /// <returns>Lista członków róży (kod 200), błąd 403 przy braku dostępu do róży lub 404, gdy brak przypisanych osób.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpGet("{rosaryId}/usersShow")]
        public async Task<IActionResult> UserShow(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var names = await _context.UsersRosary
                .Where(ur => ur.RosaryId == rosaryId && ur.User.Role > 2)
                .Select(ur => new
                {
                    UserId = ur.UserId,
                    UserName = ur.User.Name,
                    UserSurname = ur.User.Surname,
                    RosaryName = ur.Rosary.Name,
                    IsAuthorized = ur.isAuthorized
                })
                .ToListAsync();

            if (names == null || !names.Any())
            {
                return NotFound("API: nie znaleziono");
            }

            return Ok(names);
        }

        /// <summary>
        /// Pobiera listę wszystkich użytkowników posiadających rolę zelatora róży (<c>Role == 2</c>),
        /// wykorzystywaną m.in. podczas tworzenia nowej róży różańcowej i wyboru jej opiekuna.
        /// </summary>
        /// <returns>Kolekcja zelatorów zawierająca ich identyfikatory, imiona i nazwiska (200) lub kod 404, gdy brak zelatorów.</returns>
        [Authorize(Roles = "0,1")]
        [HttpGet("zelatorsShow")]
        public async Task<IActionResult> ZelatorsShow()
        {
            var names = await _context.Users
                .Where(ur => ur.Role == 2)
                .Select(ur => new
                {
                    UserId = ur.Id,
                    UserName = ur.Name,
                    UserSurname = ur.Surname,
                })
                .ToListAsync();

            if (names == null || !names.Any())
            {
                return NotFound("API: nie znaleziono");
            }

            return Ok(names);
        }

        /// <summary>
        /// Zatwierdza oczekujące zgłoszenie użytkownika do wskazanej róży różańcowej,
        /// ustawiając flagę <c>isAuthorized = true</c> w tabeli powiązań <c>UsersRosary</c>.
        /// </summary>
        /// <param name="userId">Identyfikator weryfikowanego użytkownika.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej, do której użytkownik dołącza.</param>
        /// <returns>Komunikat potwierdzający weryfikację (200), kod 403 przy braku uprawnień do róży lub 404, gdy brak wpisu.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpPut("{userId}/Authorization/{rosaryId}")]
        public async Task<IActionResult> UserAuthorization(int userId, int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var membership = await _context.UsersRosary
                .FirstOrDefaultAsync(ur => ur.UserId == userId && ur.RosaryId == rosaryId);

            if (membership == null)
            {
                return NotFound("Nie znaleziono takiego powiązania.");
            }

            membership.isAuthorized = true;

            await _context.SaveChangesAsync();
            return Ok(new { message = "Użytkownik został pomyślnie zweryfikowany!" });
        }

        /// <summary>
        /// Usuwa członkostwo (lub oczekujące zgłoszenie) wybranego użytkownika ze wskazanej róży różańcowej.
        /// Nie usuwa samego konta użytkownika z systemu.
        /// </summary>
        /// <param name="userId">Identyfikator użytkownika usuwanego z grupy różańcowej.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej.</param>
        /// <returns>Komunikat o usunięciu powiązania (200), kod 403 przy braku dostępu lub 404, gdy powiązanie nie istnieje.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpDelete("delete-membership/{userId}/{rosaryId}")]
        public async Task<IActionResult> DeleteMembership(int userId, int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var membership = await _context.UsersRosary
                .FirstOrDefaultAsync(ur => ur.UserId == userId && ur.RosaryId == rosaryId);

            if (membership == null)
            {
                return NotFound("Nie znaleziono takiego powiązania.");
            }

            _context.UsersRosary.Remove(membership);
            await _context.SaveChangesAsync();

            return Ok(new { message = "Użytkownik został usunięty z róży." });
        }

        /// <summary>
        /// Tworzy nową różę różańcową przypisaną do wybranej parafii w ramach transakcji bazodanowej
        /// oraz automatycznie dodaje do niej autoryzowane powiązania dla administratorów, głównych zelatorów i wskazanego zelatora.
        /// </summary>
        /// <param name="request">Obiekt żądania zawierający nazwę nowej róży, identyfikator parafii oraz identyfikator zelatora.</param>
        /// <returns>Komunikat potwierdzający utworzenie róży (200) lub kod 400 w razie błędu zapisu.</returns>
        [Authorize(Roles = "0,1")]
        [HttpPost("AddRosary")]
        public async Task<IActionResult> AddRosary([FromBody] RosaryAddRrquest request)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var newRosary = new Rosary
                {
                    Name = request.Name,
                    ParishValue = request.Parish
                };

                _context.Rosary.Add(newRosary);
                await _context.SaveChangesAsync();

                var userIdsToAdd = await _context.Users
                    .Where(u => u.Role == 0 || u.Role == 1 || u.Id == request.ZelatorsId)
                    .Select(u => u.Id)
                    .Distinct()
                    .ToListAsync();

                var links = userIdsToAdd.Select(userId => new UsersRosary
                {
                    RosaryId = newRosary.Id,
                    UserId = userId,
                    isAuthorized = true
                }).ToList();

                _context.UsersRosary.AddRange(links);

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Utworzono różę" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return BadRequest($"Błąd: {ex.Message}");
            }
        }

        /// <summary>
        /// Aktualizuje treść HTML oraz opcjonalny link zewnętrzny (np. YouTube) dla istniejącego rozważania
        /// zidentyfikowanego na podstawie tytułu tajemnicy i numeru dnia miesiąca.
        /// </summary>
        /// <param name="request">Model <see cref="Meditation"/> zawierający tytuł tajemnicy, numer dnia, zaktualizowaną treść i link.</param>
        /// <returns>Komunikat potwierdzający zapis zmian (200) lub kod 404, gdy nie odnaleziono wskazanego rozważania.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpPut("ModifyMeditation")]
        public async Task<IActionResult> ModifyMeditation([FromBody] Meditation request)
        {
            var meditation = await _context.Meditations
                .FirstOrDefaultAsync(ur => ur.Title == request.Title && ur.Date == request.Date);

            if (meditation == null)
            {
                return NotFound("Błąd bazy danych");
            }

            meditation.Content = request.Content;
            meditation.Link = request.Link;
            await _context.SaveChangesAsync();
            return Ok(new { message = "zmieniono treść rozważania" });
        }

        /// <summary>
        /// Pobiera listę użytkowników podlegających pod zalogowanego administratora/zelatora,
        /// zwracając ich dane kontaktowe, aktualną rolę oraz informację o dostępie do funkcji wiadomości SMS.
        /// </summary>
        /// <param name="UserRole">Minimalna wartość liczbowa roli, od której filtrowani są zwracani użytkownicy.</param>
        /// <returns>Lista użytkowników z uprawnieniami (200), kod 401 przy błędnym tokenie lub 404, gdy lista jest pusta.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpGet("usersShow/{UserRole}")]
        public async Task<IActionResult> UsersPrivilagiesShow(int UserRole)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            var users = await ManagedUsers(actorRole, actorId)
                .Where(ur => ur.Role >= UserRole)
                .Select(ur => new
                {
                    UserId = ur.Id,
                    UserName = ur.Name,
                    UserSurname = ur.Surname,
                    UserEmail = ur.Username,
                    UserRole = ur.Role,
                    UserCanSendSMS = ur.canSendSMS
                })
                .ToListAsync();

            if (users == null || !users.Any())
            {
                return NotFound("API: nie znaleziono");
            }

            return Ok(users);
        }

        /// <summary>
        /// Pobiera listę głównych zelatorów (<c>Role == 1</c>), którzy nie zostali jeszcze przypisani do żadnej parafii,
        /// aby umożliwić przypisanie opiekuna podczas tworzenia nowej parafii.
        /// </summary>
        /// <returns>Lista dostępnych głównych zelatorów (200) lub kod 404, gdy brak wolnych kandydatów.</returns>
        [Authorize(Roles = "0,1")]
        [HttpGet("MainZelatorsShow")]
        public async Task<IActionResult> MainZelatorsShow()
        {
            var names = await _context.Users
                .Where(ur => ur.Role == 1 && ur.Parish == null)
                .Select(ur => new
                {
                    UserId = ur.Id,
                    UserName = ur.Name,
                    UserSurname = ur.Surname,
                })
                .ToListAsync();

            if (names == null || !names.Any())
            {
                return NotFound("API: nie znaleziono");
            }

            return Ok(names);
        }

        /// <summary>
        /// Tworzy nową parafię w bazie danych i w jednej transakcji przypisuje jej identyfikator
        /// do wskazanego głównego zelatora parafialnego.
        /// </summary>
        /// <param name="request">Dane nowej parafii obejmujące jej nazwę oraz identyfikator wybranego głównego zelatora.</param>
        /// <returns>Komunikat o powodzeniu operacji (200), kod 404 przy nieistniejącym zelatorze lub 400 w razie błędu.</returns>
        [Authorize(Roles = "0,1")]
        [HttpPost("AddParish")]
        public async Task<IActionResult> AddParish([FromBody] ParishAddRequest request)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var newParish = new Parish
                {
                    Name = request.Name,
                };

                _context.Parishes.Add(newParish);
                await _context.SaveChangesAsync();

                var zelator = await _context.Users.FindAsync(request.ZelatorsId);
                if (zelator == null)
                {
                    await transaction.RollbackAsync();
                    return NotFound("Nie znaleziono użytkownika o podanym Id Zelatora.");
                }

                zelator.Parish = newParish.Id;
                await _context.SaveChangesAsync();

                await transaction.CommitAsync();
                return Ok(new { message = "Utworzono różę" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return BadRequest($"Błąd: {ex.Message}");
            }
        }

        /// <summary>
        /// Zmienia rolę systemową oraz uprawnienie do wysyłania wiadomości SMS dla wybranego użytkownika.
        /// Jednocześnie inkrementuje kolumnę <c>TokenVersion</c>, co natychmiast unieważnia stare tokeny JWT tego użytkownika.
        /// </summary>
        /// <param name="request">Obiekt zawierający identyfikator edytowanego użytkownika, docelową rolę i flagę dostępu do SMS.</param>
        /// <returns>Kod 200 po zapisaniu uprawnień, 403 przy próbie nadania wyższej roli niż własna lub 404, gdy brak użytkownika.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpPut("UpdatePermissions")]
        public async Task<IActionResult> UpdatePermissions([FromBody] UpdateUserRequest request)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            if (request.Role < actorRole)
            {
                return Forbid();
            }

            var target = ManagedUsers(actorRole, actorId).Where(user => user.Id == request.Id);
            var updated = await target
                .Where(user => user.Role != request.Role || user.canSendSMS != request.CanSendSMS)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(user => user.Role, request.Role)
                    .SetProperty(user => user.canSendSMS, request.CanSendSMS)
                    .SetProperty(user => user.TokenVersion, user => user.TokenVersion + 1));

            return updated > 0 || await target.AnyAsync() ? Ok() : NotFound();
        }

        /// <summary>
        /// Pobiera pełny wykaz zgód (regulaminowych, prywatności oraz kontaktowych SMS) z tabeli <c>user_consents</c>
        /// na potrzeby audytu administracyjnego (dostępne wyłącznie dla SuperAdmina – rola 0).
        /// </summary>
        /// <returns>Lista zarejestrowanych zgód wraz z adresem IP, wersją dokumentu i datą (200) lub 404, gdy brak wpisów.</returns>
        [Authorize(Roles = "0")]
        [HttpGet("ConsentsShow")]
        public async Task<IActionResult> ConsentsShow()
        {
            var names = await _context.UserConsents
                .Select(uc => new
                {
                    UserId = uc.UserId,
                    ConsentType = uc.ConsentType,
                    Status = uc.Status,
                    DocumentVersion = uc.DocumentVersion,
                    IpAddress = uc.IpAddress,
                    ExternalMemberId = uc.ExternalMemberId,
                    CreatedAt = uc.CreatedAt
                })
                .ToListAsync();

            if (names == null || !names.Any())
            {
                return NotFound("API: nie znaleziono");
            }

            return Ok(names);
        }

        /// <summary>
        /// Usuwa z bazy danych zewnętrznego uczestnika (osobę bez konta w aplikacji otrzymującą wiadomości SMS)
        /// przypisanego do określonej róży różańcowej.
        /// </summary>
        /// <param name="userId">Identyfikator rekordu w tabeli <c>ExternalMembers</c>.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej, do której przypisany jest numer.</param>
        /// <returns>Komunikat o usunięciu wpisu (200), kod 403 przy braku uprawnień do róży lub 404, gdy rekord nie istnieje.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpDelete("deleteExternalNumber/{userId}/{rosaryId}")]
        public async Task<IActionResult> DeleteExternalNumber(int userId, int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var membership = await _context.ExternalMembers
                .FirstOrDefaultAsync(ur => ur.Id == userId && ur.RosaryId == rosaryId);

            if (membership == null)
            {
                return NotFound("Nie znaleziono takiego powiązania.");
            }

            _context.ExternalMembers.Remove(membership);
            await _context.SaveChangesAsync();

            return Ok(new { message = "Użytkownik został usunięty z róży." });
        }

        /// <summary>
        /// Rejestruje nowego zewnętrznego członka róży (imię, nazwisko, numer telefonu do powiadomień SMS)
        /// oraz zapisuje powiązane potwierdzenie zgody na kontakt SMS wraz z adresem IP zgłaszającego.
        /// </summary>
        /// <param name="request">Dane zewnętrznego uczestnika, identyfikator róży oraz publiczny adres IP potwierdzającego zgodę.</param>
        /// <returns>Komunikat potwierdzający dodanie osoby (200), kod 403 przy braku dostępu do róży lub 500 w razie błędu zapisu.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpPost("AddExternalMember")]
        public async Task<IActionResult> AddExternalMember([FromBody] ExternalMemberRequest request)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, request.RosaryId))
            {
                return Forbid();
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var newExMember = new ExternalMember
                {
                    Name = request.FirstName,
                    Surname = request.LastName,
                    PhoneNumber = request.PhoneNumber,
                    RosaryId = request.RosaryId,
                    CreatedAt = DateTime.Now
                };

                _context.ExternalMembers.Add(newExMember);
                await _context.SaveChangesAsync();

                var consent = new UserConsent
                {
                    ExternalMemberId = newExMember.Id,
                    ConsentType = "sms_contact_consent",
                    Status = "accepted",
                    DocumentVersion = "v1.0_2026-03",
                    IpAddress = request.UserIp ?? "unknown",
                    CreatedAt = DateTime.UtcNow
                };

                _context.UserConsents.Add(consent);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Konto zostało utworzone pomyślnie!" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Nie udało się dodać uczestnika zewnętrznego.");
                return Problem(title: "Nie udało się dodać uczestnika zewnętrznego.", statusCode: 500);
            }
        }

        /// <summary>
        /// Aktualizuje imię, nazwisko oraz numer telefonu istniejącego zewnętrznego uczestnika róży różańcowej
        /// po uprzednim sprawdzeniu uprawnień edytującego do danej róży.
        /// </summary>
        /// <param name="request">Obiekt zawierający identyfikator zewnętrznego członka oraz zaktualizowane dane kontaktowe.</param>
        /// <returns>Kod 200 po pomyślnej aktualizacji, 403 przy braku dostępu do róży lub 404, gdy nie znaleziono rekordu.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpPut("UpdateExternalMember")]
        public async Task<IActionResult> UpdateExternalMember([FromBody] UpdateExternalMemberRequest request)
        {
            var user = await _context.ExternalMembers.FirstOrDefaultAsync(ur => ur.Id == request.Id);
            if (user == null)
            {
                return NotFound();
            }

            if (!await RosaryAccess.CanAccessAsync(_context, User, user.RosaryId))
            {
                return Forbid();
            }

            user.Name = request.Name;
            user.Surname = request.Surname;
            user.PhoneNumber = request.PhoneNumber;
            await _context.SaveChangesAsync();
            return Ok();
        }

        /// <summary>
        /// Trwale usuwa konto wskazanego użytkownika z bazy danych z poziomu panelu administracyjnego,
        /// pod warunkiem że zalogowany administrator/zelator posiada wyższe uprawnienia niż usuwane konto.
        /// </summary>
        /// <param name="request">Obiekt żądania zawierający identyfikator konta przeznaczonego do usunięcia.</param>
        /// <returns>Komunikat potwierdzający usunięcie konta (200), kod 401 w razie braku uprawnień/użytkownika lub 500 przy błędzie bazy.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpDelete("deleteUser")]
        public async Task<IActionResult> DeleteAccount([FromBody] DeleteRequest request)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            var user = await ManagedUsers(actorRole, actorId).FirstOrDefaultAsync(u => u.Id == request.Id);
            if (user == null)
            {
                return Unauthorized("Nieznaleziono");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                _context.Users.Remove(user);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Konto zostało usunięte" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return StatusCode(500, $"Błąd: {ex.Message} | Inner: {ex.InnerException?.Message}");
            }
        }
    }
}
