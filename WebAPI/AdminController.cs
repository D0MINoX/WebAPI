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
                var actorParishes = _context.Users
                    .Where(u => u.Id == actorId && u.Parish != null)
                    .Select(u => u.Parish);

                return users.Where(u => u.Parish != null && actorParishes.Contains(u.Parish));
            }

            var ownRosaries = _context.UsersRosary
                .Where(membership => membership.UserId == actorId && membership.isAuthorized)
                .Select(membership => membership.RosaryId);

            return users.Where(user => user.UserRosaries.Any(membership => membership.isAuthorized && ownRosaries.Contains(membership.RosaryId)));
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
        /// Pobiera listę użytkowników uprawnionych do pełnienia roli zelatora róży (<c>Role == 1</c> – Główny Zelator lub <c>Role == 2</c> – Zelator)
        /// w zakresie uprawnień wywołującego (wszyscy dla administratora, z własnej parafii lub bez przypisanej parafii dla głównego zelatora).
        /// </summary>
        /// <returns>Kolekcja kandydatów na zelatora zawierająca ich identyfikatory, imiona, nazwiska oraz rolę (200) lub kod 401/404.</returns>
        [Authorize(Roles = "0,1")]
        [HttpGet("zelatorsShow")]
        public async Task<IActionResult> ZelatorsShow()
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            IQueryable<User> query = _context.Users.Where(ur => ur.Role == 1 || ur.Role == 2);
            if (actorRole == 1)
            {
                int? actorParish = await _context.Users
                    .Where(u => u.Id == actorId)
                    .Select(u => u.Parish)
                    .SingleOrDefaultAsync();

                if (!actorParish.HasValue)
                {
                    return NotFound("API: nie znaleziono");
                }

                query = query.Where(u => u.Parish == actorParish.Value || u.Parish == null);
            }

            var names = await query
                .OrderBy(ur => ur.Role)
                .ThenBy(ur => ur.Surname)
                .ThenBy(ur => ur.Name)
                .Select(ur => new
                {
                    UserId = ur.Id,
                    UserName = ur.Name,
                    UserSurname = ur.Surname,
                    UserRole = ur.Role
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
        /// weryfikując limit 20 członków (zatwierdzeni użytkownicy z rolą >= 2 oraz zewnętrzni odbiorcy SMS)
        /// i ustawiając flagę <c>isAuthorized = true</c> w tabeli powiązań <c>UsersRosary</c>.
        /// </summary>
        /// <param name="userId">Identyfikator weryfikowanego użytkownika.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej, do której użytkownik dołącza.</param>
        /// <returns>Komunikat potwierdzający weryfikację (200), kod 400 przy osiągnięciu limitu 20 członków, 403 przy braku uprawnień lub 404, gdy brak wpisu.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpPut("{userId}/Authorization/{rosaryId}")]
        public async Task<IActionResult> UserAuthorization(int userId, int rosaryId)
        {
            const int MaxRosaryMembers = 20;

            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var membership = await _context.UsersRosary
                .Include(ur => ur.User)
                .FirstOrDefaultAsync(ur => ur.UserId == userId && ur.RosaryId == rosaryId);

            if (membership == null)
            {
                return NotFound("Nie znaleziono takiego powiązania.");
            }

            if (!membership.isAuthorized && (membership.User == null || membership.User.Role >= 1))
            {
                int authorizedMembersCount = await _context.UsersRosary
                    .CountAsync(ur => ur.RosaryId == rosaryId && ur.isAuthorized && ur.User.Role >= 1);
                int externalMembersCount = await _context.ExternalMembers
                    .CountAsync(em => em.RosaryId == rosaryId);

                if (authorizedMembersCount + externalMembersCount >= MaxRosaryMembers)
                {
                    return BadRequest($"Ta róża ma już komplet {MaxRosaryMembers} członków.");
                }
            }

            membership.isAuthorized = true;

            await _context.SaveChangesAsync();
            return Ok(new { message = "Użytkownik został pomyślnie zweryfikowany!" });
        }

        /// <summary>
        /// Usuwa członkostwo (lub oczekujące zgłoszenie) wybranego użytkownika ze wskazanej róży różańcowej.
        /// Chroni wyższe oraz równe role przed usunięciem przez niższego rangą lidera i nie usuwa samego konta użytkownika z systemu.
        /// </summary>
        /// <param name="userId">Identyfikator użytkownika usuwanego z grupy różańcowej.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej.</param>
        /// <returns>Komunikat o usunięciu powiązania (200), kod 401/403 przy braku dostępu lub 404, gdy powiązanie nie istnieje.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpDelete("delete-membership/{userId}/{rosaryId}")]
        public async Task<IActionResult> DeleteMembership(int userId, int rosaryId)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var membership = await _context.UsersRosary
                .Include(ur => ur.User)
                .FirstOrDefaultAsync(ur => ur.UserId == userId && ur.RosaryId == rosaryId);

            if (membership == null)
            {
                return NotFound("Nie znaleziono takiego powiązania.");
            }

            if (actorRole > 0 && userId != actorId && membership.User != null && membership.User.Role <= actorRole)
            {
                return Forbid();
            }

            _context.UsersRosary.Remove(membership);
            await _context.SaveChangesAsync();

            return Ok(new { message = "Użytkownik został usunięty z róży." });
        }

        /// <summary>
        /// Tworzy nową różę różańcową przypisaną do wybranej parafii w ramach transakcji bazodanowej
        /// (dla roli 1 wyłącznie w obrębie własnej parafii) oraz dodaje autoryzowane powiązania dla administratorów,
        /// moderatorów parafialnych tej parafii i wskazanego zelatora (<c>Role == 2</c>).
        /// </summary>
        /// <param name="request">Obiekt żądania zawierający nazwę nowej róży, identyfikator parafii oraz identyfikator zelatora.</param>
        /// <returns>Komunikat potwierdzający utworzenie róży (200), kod 400/403/404 przy błędnych danych lub 500 w razie błędu zapisu.</returns>
        [Authorize(Roles = "0,1")]
        [HttpPost("AddRosary")]
        public async Task<IActionResult> AddRosary([FromBody] RosaryAddRrquest request)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest("Nazwa róży jest wymagana.");
            }

            if (actorRole == 1)
            {
                int? actorParish = await _context.Users
                    .Where(u => u.Id == actorId)
                    .Select(u => u.Parish)
                    .SingleOrDefaultAsync();

                if (!actorParish.HasValue || actorParish.Value != request.Parish)
                {
                    return Forbid();
                }
            }

            if (!await _context.Parishes.AnyAsync(p => p.Id == request.Parish))
            {
                return NotFound("Nie znaleziono wskazanej parafii.");
            }

            User? assignedZelator = null;
            if (request.ZelatorsId.HasValue && request.ZelatorsId.Value > 0)
            {
                assignedZelator = await _context.Users.FindAsync(request.ZelatorsId.Value);
                if (assignedZelator == null || (assignedZelator.Role != 1 && assignedZelator.Role != 2))
                {
                    return BadRequest("Wskazany opiekun musi być istniejącym użytkownikiem z rolą Zelatora lub Głównego Zelatora.");
                }

                if (actorRole == 1 && assignedZelator.Parish.HasValue && assignedZelator.Parish.Value != request.Parish)
                {
                    return Forbid();
                }
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var newRosary = new Rosary
                {
                    Name = request.Name.Trim(),
                    ParishValue = request.Parish
                };

                _context.Rosary.Add(newRosary);
                await _context.SaveChangesAsync();

                if (assignedZelator != null)
                {
                    if (!assignedZelator.Parish.HasValue)
                    {
                        assignedZelator.Parish = request.Parish;
                    }

                    _context.UsersRosary.Add(new UsersRosary
                    {
                        RosaryId = newRosary.Id,
                        UserId = assignedZelator.Id,
                        isAuthorized = true
                    });

                    await _context.SaveChangesAsync();
                }

                await transaction.CommitAsync();
                return Ok(new { message = "Utworzono różę" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd podczas tworzenia róży różańcowej.");
                return Problem(title: "Nie udało się utworzyć róży.", statusCode: 500);
            }
        }

        /// <summary>
        /// Aktualizuje treść HTML dla istniejącego rozważania
        /// zidentyfikowanego na podstawie tytułu tajemnicy i numeru dnia miesiąca (dostępne wyłącznie dla administratora – rola 0).
        /// </summary>
        /// <param name="request">Model DTO <see cref="ModifyMeditationRequest"/> zawierający tytuł tajemnicy, numer dnia oraz zaktualizowaną treść.</param>
        /// <returns>Komunikat potwierdzający zapis zmian (200) lub kod 404, gdy nie odnaleziono wskazanego rozważania.</returns>
        [Authorize(Roles = "0")]
        [HttpPut("ModifyMeditation")]
        public async Task<IActionResult> ModifyMeditation([FromBody] ModifyMeditationRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Content))
            {
                return BadRequest("Tytuł oraz treść rozważania są wymagane.");
            }

            var meditation = await _context.Meditations
                .FirstOrDefaultAsync(ur => ur.Title == request.Title.Trim() && ur.Date == request.Date);

            if (meditation == null)
            {
                return NotFound("Nie znaleziono wskazanego rozważania.");
            }

            meditation.Content = request.Content;
            await _context.SaveChangesAsync();
            return Ok(new { message = "zmieniono treść rozważania" });
        }

        /// <summary>
        /// Pobiera listę użytkowników podlegających pod zalogowanego administratora/zelatora,
        /// zwracając ich dane kontaktowe, aktualną rolę oraz informację o dostępie do funkcji wiadomości SMS.
        /// </summary>
        /// <param name="UserRole">Minimalna wartość liczbowa roli, od której filtrowani są zwracani użytkownicy.</param>
        /// <returns>Lista użytkowników z uprawnieniami (200), kod 401 przy błędnym tokenie lub 404, gdy lista jest pusta.</returns>
        [Authorize(Roles = "0,1")]
        [HttpGet("usersShow/{UserRole}")]
        public async Task<IActionResult> UsersPrivilagiesShow(int UserRole)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            var rawUsers = await ManagedUsers(actorRole, actorId)
                .Where(ur => ur.Role >= UserRole)
                .Select(ur => new
                {
                    UserId = ur.Id,
                    UserName = ur.Name,
                    UserSurname = ur.Surname,
                    UserEmail = ur.Username,
                    UserRole = ur.Role,
                    UserCanSendSMS = ur.canSendSMS,
                    ParishName = ur.Parish.HasValue
                        ? _context.Parishes
                            .Where(p => p.Id == ur.Parish.Value)
                            .Select(p => p.Name)
                            .FirstOrDefault()
                        : null,
                    RosaryNames = ur.UserRosaries
                        .Where(m => m.isAuthorized)
                        .Select(m => m.Rosary.Name)
                        .ToList()
                })
                .ToListAsync();

            if (rawUsers == null || !rawUsers.Any())
            {
                return NotFound("API: nie znaleziono");
            }

            var users = rawUsers.Select(u => new
            {
                u.UserId,
                u.UserName,
                u.UserSurname,
                u.UserEmail,
                u.UserRole,
                u.UserCanSendSMS,
                u.ParishName,
                RosaryName = u.UserRole == 0 || u.RosaryNames.Count == 0
                    ? null
                    : string.Join(", ", u.RosaryNames)
            }).ToList();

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
        /// Tworzy nową parafię w bazie danych i opcjonalnie w jednej transakcji przypisuje jej identyfikator
        /// do wskazanego głównego zelatora parafialnego (<c>Role == 1</c>). Operacja dostępna wyłącznie dla Administratora (rola 0).
        /// </summary>
        /// <param name="request">Dane nowej parafii obejmujące jej nazwę, opcjonalną miejscowość oraz opcjonalny identyfikator głównego zelatora.</param>
        /// <returns>Komunikat o powodzeniu operacji (200), kod 400/404 przy błędnych danych lub 500 w razie błędu.</returns>
        [Authorize(Roles = "0")]
        [HttpPost("AddParish")]
        public async Task<IActionResult> AddParish([FromBody] ParishAddRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest("Nazwa parafii jest wymagana.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                User? zelator = null;
                if (request.ZelatorsId.HasValue && request.ZelatorsId.Value > 0)
                {
                    zelator = await _context.Users.FindAsync(request.ZelatorsId.Value);
                    if (zelator == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound("Nie znaleziono użytkownika o podanym Id Zelatora.");
                    }

                    if (zelator.Role != 1)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest("Wskazany użytkownik nie posiada roli Głównego Zelatora (Moderatora parafialnego).");
                    }
                }

                var newParish = new Parish
                {
                    Name = request.Name.Trim(),
                    City = string.IsNullOrWhiteSpace(request.City) ? null : request.City.Trim(),
                };

                _context.Parishes.Add(newParish);
                await _context.SaveChangesAsync();

                if (zelator != null)
                {
                    zelator.Parish = newParish.Id;
                    await _context.SaveChangesAsync();
                }

                await transaction.CommitAsync();
                return Ok(new { message = "Utworzono parafię" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd podczas tworzenia parafii.");
                return Problem(title: "Nie udało się utworzyć parafii.", statusCode: 500);
            }
        }

        /// <summary>
        /// Zmienia rolę systemową oraz uprawnienie do wysyłania wiadomości SMS dla wybranego użytkownika (dostępne wyłącznie dla ról 0 i 1).
        /// Moderator parafialny (rola 1) może nadawać wyłącznie role niższe od swojej (2 lub 3) w obrębie własnej parafii.
        /// Jednocześnie inkrementuje kolumnę <c>TokenVersion</c>, co natychmiast unieważnia stare tokeny JWT tego użytkownika.
        /// </summary>
        /// <param name="request">Obiekt zawierający identyfikator edytowanego użytkownika, docelową rolę (0–3) i flagę dostępu do SMS.</param>
        /// <returns>Kod 200 po zapisaniu uprawnień, 403 przy próbie edycji siebie lub nadania równej/wyższej roli albo 404, gdy brak użytkownika.</returns>
        [Authorize(Roles = "0,1")]
        [HttpPut("UpdatePermissions")]
        public async Task<IActionResult> UpdatePermissions([FromBody] UpdateUserRequest request)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            if (request.Id == actorId)
            {
                return Forbid();
            }

            if (actorRole > 0 && request.Role <= actorRole)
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

                string clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var consent = new UserConsent
                {
                    ExternalMemberId = newExMember.Id,
                    ConsentType = "sms_contact_consent",
                    Status = "accepted",
                    DocumentVersion = "v1.1_2026-12-08",
                    IpAddress = clientIp,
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
        /// Trwale usuwa konto wskazanego użytkownika z bazy danych z poziomu panelu administracyjnego (wyłącznie dla Administratora – rola 0).
        /// W ramach transakcji usuwa także wpisy w <c>user_consents</c> oraz anonimizuje autorstwo ogłoszeń.
        /// </summary>
        /// <param name="request">Obiekt żądania zawierający identyfikator konta przeznaczonego do usunięcia.</param>
        /// <returns>Komunikat potwierdzający usunięcie konta (200), kod 403 przy próbie usunięcia własnego konta, 404 gdy brak użytkownika lub 500 przy błędzie bazy.</returns>
        [Authorize(Roles = "0")]
        [HttpDelete("deleteUser")]
        public async Task<IActionResult> DeleteAccount([FromBody] DeleteRequest request)
        {
            if (!TryGetActor(out int actorRole, out int actorId))
            {
                return Unauthorized();
            }

            if (request == null || request.Id == actorId)
            {
                return Forbid();
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == request.Id);
            if (user == null)
            {
                return NotFound("Nie znaleziono użytkownika.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var userConsents = await _context.UserConsents
                    .Where(c => c.UserId == user.Id)
                    .ToListAsync();
                if (userConsents.Count > 0)
                {
                    _context.UserConsents.RemoveRange(userConsents);
                }

                string fullName = $"{user.Name} {user.Surname}".Trim();
                if (!string.IsNullOrWhiteSpace(fullName))
                {
                    var userRosaryIds = await _context.UsersRosary
                        .Where(ur => ur.UserId == user.Id)
                        .Select(ur => ur.RosaryId)
                        .ToListAsync();

                    if (userRosaryIds.Count > 0)
                    {
                        var authoredMessages = await _context.RosaryMessages
                            .Where(m => userRosaryIds.Contains(m.RosaryId) && m.AuthorName == fullName)
                            .ToListAsync();

                        foreach (var message in authoredMessages)
                        {
                            message.AuthorName = "Usunięty użytkownik";
                        }
                    }
                }

                _context.Users.Remove(user);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Konto zostało usunięte" });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd podczas usuwania konta użytkownika {UserId}.", request.Id);
                return Problem(title: "Nie udało się usunąć konta użytkownika.", statusCode: 500);
            }
        }

        /// <summary>
        /// Pobiera szczegółowe informacje o wskazanej róży różańcowej: nazwę, przypisaną parafię, bieżącego zelatora oraz liczbę zatwierdzonych członków.
        /// Wykorzystywane na stronie zarządzania pojedynczą różą w panelu administracyjnym.
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej.</param>
        /// <returns>Obiekt szczegółów róży (200), kod 403 przy braku dostępu lub 404, gdy róża nie istnieje.</returns>
        [Authorize(Roles = "0,1,2")]
        [HttpGet("rosary/{rosaryId}/details")]
        public async Task<IActionResult> GetRosaryDetails(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var rosary = await _context.Rosary
                .Include(r => r.Parish)
                .FirstOrDefaultAsync(r => r.Id == rosaryId);

            if (rosary == null)
            {
                return NotFound("Nie znaleziono róży różańcowej.");
            }

            var zelator = await _context.UsersRosary
                .Where(ur => ur.RosaryId == rosaryId && ur.isAuthorized && (ur.User.Role == 2 || ur.User.Role == 1))
                .OrderByDescending(ur => ur.User.Role)
                .Select(ur => new { ur.User.Id, FullName = ur.User.Name + " " + ur.User.Surname })
                .FirstOrDefaultAsync();

            int authorizedMembers = await _context.UsersRosary
                .CountAsync(ur => ur.RosaryId == rosaryId && ur.isAuthorized && ur.User.Role >= 1);
            int externalMembers = await _context.ExternalMembers
                .CountAsync(em => em.RosaryId == rosaryId);

            return Ok(new
            {
                Id = rosary.Id,
                Name = rosary.Name,
                ParishId = rosary.ParishValue,
                ParishName = rosary.Parish?.Name ?? "Brak parafii",
                ZelatorId = zelator?.Id,
                ZelatorName = zelator?.FullName ?? "Brak przypisanego zelatora",
                MemberCount = authorizedMembers + externalMembers
            });
        }

        /// <summary>
        /// Aktualizuje nazwę wskazanej róży różańcowej oraz opcjonalnie zmienia przypisanego do niej zelatora (<c>Role == 2</c>).
        /// Dostępne dla głównego administratora oraz głównego zelatora parafii mającego dostęp do danej róży.
        /// </summary>
        /// <param name="rosaryId">Identyfikator edytowanej róży różańcowej.</param>
        /// <param name="request">Nowa nazwa róży oraz opcjonalny identyfikator nowego zelatora.</param>
        /// <returns>Potwierdzenie zapisu zmian (200), kod 400 dla pustej nazwy lub nieprawidłowego zelatora, 403 przy braku dostępu albo 404, gdy róża nie istnieje.</returns>
        [Authorize(Roles = "0,1")]
        [HttpPut("UpdateRosary/{rosaryId}")]
        public async Task<IActionResult> UpdateRosary(int rosaryId, [FromBody] UpdateRosaryRequest request)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest("Nazwa róży jest wymagana.");
            }

            var rosary = await _context.Rosary.FirstOrDefaultAsync(r => r.Id == rosaryId);
            if (rosary == null)
            {
                return NotFound("Nie znaleziono róży różańcowej.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                rosary.Name = request.Name.Trim();

                if (request.ZelatorId.HasValue)
                {
                    var oldZelatorLinks = await _context.UsersRosary
                        .Where(ur => ur.RosaryId == rosaryId
                            && (ur.User.Role == 1 || ur.User.Role == 2)
                            && ur.UserId != request.ZelatorId.Value)
                        .ToListAsync();

                    if (oldZelatorLinks.Count > 0)
                    {
                        _context.UsersRosary.RemoveRange(oldZelatorLinks);
                    }

                    if (request.ZelatorId.Value > 0)
                    {
                        var newZelator = await _context.Users
                            .FirstOrDefaultAsync(u => u.Id == request.ZelatorId.Value && (u.Role == 1 || u.Role == 2));
                        if (newZelator == null)
                        {
                            await transaction.RollbackAsync();
                            return BadRequest("Wybrany użytkownik nie posiada roli zelatora ani głównego zelatora.");
                        }

                        if (!newZelator.Parish.HasValue)
                        {
                            newZelator.Parish = rosary.ParishValue;
                        }

                        var newZelatorLink = await _context.UsersRosary
                            .FirstOrDefaultAsync(ur => ur.RosaryId == rosaryId && ur.UserId == request.ZelatorId.Value);

                        if (newZelatorLink == null)
                        {
                            _context.UsersRosary.Add(new UsersRosary
                            {
                                RosaryId = rosaryId,
                                UserId = request.ZelatorId.Value,
                                isAuthorized = true
                            });
                        }
                        else
                        {
                            newZelatorLink.isAuthorized = true;
                        }
                    }
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Zapisano zmiany w róży różańcowej." });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd aktualizacji róży {RosaryId}.", rosaryId);
                return Problem(title: "Nie udało się zapisać zmian w róży różańcowej.", statusCode: 500);
            }
        }

        /// <summary>
        /// Trwale usuwa wybraną różę różańcową wraz z jej wiadomościami, powiązaniami członków oraz zewnętrznymi numerami telefonów
        /// (z zachowaniem wpisów audytowych w tabeli <c>user_consents</c>).
        /// </summary>
        /// <param name="rosaryId">Identyfikator róży różańcowej przeznaczonej do usunięcia.</param>
        /// <returns>Komunikat o usunięciu róży (200), kod 403 przy braku dostępu, 404 przy braku róży lub 500 w razie błędu transakcji.</returns>
        [Authorize(Roles = "0,1")]
        [HttpDelete("DeleteRosary/{rosaryId}")]
        public async Task<IActionResult> DeleteRosary(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
            {
                return Forbid();
            }

            var rosary = await _context.Rosary.FirstOrDefaultAsync(r => r.Id == rosaryId);
            if (rosary == null)
            {
                return NotFound("Nie znaleziono róży różańcowej.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var externalMembers = await _context.ExternalMembers
                    .Where(em => em.RosaryId == rosaryId)
                    .ToListAsync();

                if (externalMembers.Count > 0)
                {
                    var externalIds = externalMembers.Select(em => em.Id).ToList();
                    var relatedConsents = await _context.UserConsents
                        .Where(uc => uc.ExternalMemberId.HasValue && externalIds.Contains(uc.ExternalMemberId.Value))
                        .ToListAsync();

                    foreach (var consent in relatedConsents)
                    {
                        consent.ExternalMemberId = null;
                    }

                    _context.ExternalMembers.RemoveRange(externalMembers);
                }

                var messages = await _context.RosaryMessages
                    .Where(m => m.RosaryId == rosaryId)
                    .ToListAsync();
                if (messages.Count > 0)
                {
                    _context.RosaryMessages.RemoveRange(messages);
                }

                var memberships = await _context.UsersRosary
                    .Where(ur => ur.RosaryId == rosaryId)
                    .ToListAsync();
                if (memberships.Count > 0)
                {
                    _context.UsersRosary.RemoveRange(memberships);
                }

                _context.Rosary.Remove(rosary);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Róża różańcowa została usunięta." });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd usuwania róży {RosaryId}.", rosaryId);
                return Problem(title: "Nie udało się usunąć róży różańcowej.", statusCode: 500);
            }
        }

        /// <summary>
        /// Pobiera szczegółowy wykaz wszystkich parafii w systemie wraz z przypisanym głównym zelatorem oraz liczbą działających w parafii róż.
        /// Dostępne wyłącznie dla głównego administratora (rola 0).
        /// </summary>
        /// <returns>Posortowana lista parafii z metadanymi zarządzania (200).</returns>
        [Authorize(Roles = "0")]
        [HttpGet("ParishesDetails")]
        public async Task<IActionResult> GetParishesDetails()
        {
            var parishes = await _context.Parishes
                .OrderBy(p => p.Name)
                .Select(p => new
                {
                    Id = p.Id,
                    Name = p.Name,
                    City = p.City,
                    RosariesCount = _context.Rosary.Count(r => r.ParishValue == p.Id),
                    MainZelator = _context.Users
                        .Where(u => u.Role == 1 && u.Parish == p.Id)
                        .Select(u => new { u.Id, FullName = u.Name + " " + u.Surname })
                        .FirstOrDefault()
                })
                .ToListAsync();

            var result = parishes.Select(p => new
            {
                p.Id,
                p.Name,
                p.City,
                p.RosariesCount,
                MainZelatorId = p.MainZelator?.Id,
                MainZelatorName = p.MainZelator?.FullName ?? "Nieprzypisany"
            }).ToList();

            return Ok(result);
        }

        /// <summary>
        /// Aktualizuje nazwę istniejącej parafii oraz opcjonalnie zmienia przypisanego do niej głównego zelatora (<c>Role == 1</c>).
        /// Przekazanie <c>ZelatorId == 0</c> odpina obecnego głównego zelatora bez przypisywania nowego.
        /// </summary>
        /// <param name="parishId">Identyfikator edytowanej parafii.</param>
        /// <param name="request">Nowa nazwa parafii oraz opcjonalny identyfikator głównego zelatora.</param>
        /// <returns>Potwierdzenie zapisu zmian (200), kod 400 przy błędnych danych lub 404, gdy parafia nie istnieje.</returns>
        [Authorize(Roles = "0")]
        [HttpPut("UpdateParish/{parishId}")]
        public async Task<IActionResult> UpdateParish(int parishId, [FromBody] UpdateParishRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest("Nazwa parafii jest wymagana.");
            }

            var parish = await _context.Parishes.FirstOrDefaultAsync(p => p.Id == parishId);
            if (parish == null)
            {
                return NotFound("Nie znaleziono parafii.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                parish.Name = request.Name.Trim();
                if (request.City != null)
                {
                    parish.City = string.IsNullOrWhiteSpace(request.City) ? null : request.City.Trim();
                }

                if (request.ZelatorId.HasValue)
                {
                    var currentZelators = await _context.Users
                        .Where(u => u.Role == 1 && u.Parish == parishId && u.Id != request.ZelatorId.Value)
                        .ToListAsync();
                    foreach (var oldZelator in currentZelators)
                    {
                        oldZelator.Parish = null;
                    }

                    if (request.ZelatorId.Value > 0)
                    {
                        var newZelator = await _context.Users
                            .FirstOrDefaultAsync(u => u.Id == request.ZelatorId.Value && u.Role == 1);
                        if (newZelator == null)
                        {
                            await transaction.RollbackAsync();
                            return BadRequest("Wybrany użytkownik nie posiada roli głównego zelatora.");
                        }

                        newZelator.Parish = parishId;
                    }
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Zapisano zmiany w parafii." });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd aktualizacji parafii {ParishId}.", parishId);
                return Problem(title: "Nie udało się zapisać zmian w parafii.", statusCode: 500);
            }
        }

        /// <summary>
        /// Usuwa wskazaną parafię z bazy danych, pod warunkiem że nie są do niej przypisane żadne róże różańcowe.
        /// Użytkownikom powiązanym wcześniej z tą parafią zeruje pole <c>Parish</c> w ramach tej samej transakcji.
        /// </summary>
        /// <param name="parishId">Identyfikator parafii przeznaczonej do usunięcia.</param>
        /// <returns>Komunikat potwierdzający usunięcie (200), kod 400 przy istniejących różach lub 404, gdy parafia nie istnieje.</returns>
        [Authorize(Roles = "0")]
        [HttpDelete("DeleteParish/{parishId}")]
        public async Task<IActionResult> DeleteParish(int parishId)
        {
            var parish = await _context.Parishes.FirstOrDefaultAsync(p => p.Id == parishId);
            if (parish == null)
            {
                return NotFound("Nie znaleziono parafii.");
            }

            if (await _context.Rosary.AnyAsync(r => r.ParishValue == parishId))
            {
                return BadRequest("Nie można usunąć parafii, do której przypisane są róże różańcowe. Najpierw usuń wszystkie róże z tej parafii.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var parishUsers = await _context.Users
                    .Where(u => u.Parish == parishId)
                    .ToListAsync();
                foreach (var user in parishUsers)
                {
                    user.Parish = null;
                }

                _context.Parishes.Remove(parish);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return Ok(new { message = "Parafia została usunięta." });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "Błąd usuwania parafii {ParishId}.", parishId);
                return Problem(title: "Nie udało się usunąć parafii.", statusCode: 500);
            }
        }

        /// <summary>
        /// Rekord transportowy (DTO) przenoszący dane aktualizacji nazwy i zelatora istniejącej róży różańcowej.
        /// </summary>
        /// <param name="Name">Nowa nazwa róży różańcowej.</param>
        /// <param name="ZelatorId">Opcjonalny identyfikator nowego zelatora róży (<c>Role == 2</c>).</param>
        public sealed record UpdateRosaryRequest(string Name, int? ZelatorId);

        /// <summary>
        /// Rekord transportowy (DTO) przenoszący dane aktualizacji nazwy i głównego zelatora istniejącej parafii.
        /// </summary>
        /// <param name="Name">Nowa nazwa parafii.</param>
        /// <param name="ZelatorId">Opcjonalny identyfikator głównego zelatora (<c>Role == 1</c>) lub <c>0</c>, aby odpiąć przypisanie.</param>
        public sealed record UpdateParishRequest(string Name, int? ZelatorId, string? City = null);

        /// <summary>
        /// Rekord transportowy (DTO) służący do aktualizacji treści istniejącego rozważania różańcowego.
        /// </summary>
        /// <param name="Title">Pełna nazwa tajemnicy różańcowej.</param>
        /// <param name="Date">Numer dnia rozważania (0–31).</param>
        /// <param name="Content">Nowa treść HTML rozważania.</param>
        public sealed record ModifyMeditationRequest(string Title, int Date, string Content);
    }
}
