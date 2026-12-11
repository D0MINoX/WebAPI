using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using WebAPI.Data;
using WebAPI.Models;

/// <summary>
/// Kontroler uwierzytelniania i zarządzania własnym kontem użytkownika w systemie „Różańcowy Szlak”.
/// Obsługuje logowanie z generowaniem tokenu JWT, rejestrację z zapisem zgód, edycję profilu,
/// zmianę hasła, weryfikację uprawnień SMS oraz samodzielne usunięcie konta.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    internal const string TokenVersionClaim = "token_version";

    private readonly ApplicationDbContext _context;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuthController> _logger;

    /// <summary>
    /// Inicjalizuje nową instancję kontrolera <see cref="AuthController"/>.
    /// </summary>
    /// <param name="context">Kontekst bazy danych Entity Framework Core służący do dostępu do tabel użytkowników i zgód.</param>
    /// <param name="configuration">Konfiguracja aplikacji udostępniająca m.in. klucz podpisu JWT (<c>JwtSettings:SecretKey</c>).</param>
    /// <param name="logger">Rejestrator zdarzeń i błędów uwierzytelniania po stronie serwera.</param>
    public AuthController(
        ApplicationDbContext context,
        IConfiguration configuration,
        ILogger<AuthController> logger)
    {
        _context = context;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Uwierzytelnia użytkownika na podstawie adresu e-mail (loginu) i hasła,
    /// weryfikując skrót BCrypt oraz zwracając podpisany token JWT do autoryzacji kolejnych zapytań.
    /// </summary>
    /// <param name="request">Dane logowania obejmujące nazwę użytkownika (<c>Username</c>) oraz hasło w postaci jawnej.</param>
    /// <returns>Obiekt JSON z wygenerowanym tokenem JWT (200) lub kod 401 w przypadku błędnego loginu bądź hasła.</returns>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
        {
            return Unauthorized("Nieprawidłowy login lub hasło");
        }

        string normalizedUsername = request.Username.Trim();
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Username == normalizedUsername);

        if (user == null || !VerifyPassword(request.Password, user.PasswordHash))
        {
            return Unauthorized("Nieprawidłowy login lub hasło");
        }

        return Ok(new { Token = CreateToken(user) });
    }

    /// <summary>
    /// Tworzy i podpisuje algorytmem HMAC-SHA256 token JWT zawierający wystawcę (<c>Issuer</c>), odbiorcę (<c>Audience</c>),
    /// imię i nazwisko, identyfikator, rolę, e-mail oraz numer wersji sesji (<c>token_version</c>).
    /// </summary>
    /// <param name="user">Encja zalogowanego użytkownika, dla którego generowany jest token dostępowy.</param>
    /// <returns>Zserializowany ciąg znaków reprezentujący token JWT Bearer.</returns>
    private string CreateToken(User user)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = Encoding.UTF8.GetBytes(_configuration["JwtSettings:SecretKey"]!);
        string issuer = string.IsNullOrWhiteSpace(_configuration["JwtSettings:Issuer"])
            ? "https://api.rosaryapi.pl"
            : _configuration["JwtSettings:Issuer"]!;
        string audience = string.IsNullOrWhiteSpace(_configuration["JwtSettings:Audience"])
            ? "com.sbakapps.rozancowyszlak"
            : _configuration["JwtSettings:Audience"]!;

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, user.Name + " " + user.Surname),
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Role, user.Role.ToString()),
                new Claim(ClaimTypes.Email, user.Username),
                new Claim(TokenVersionClaim, user.TokenVersion.ToString(), ClaimValueTypes.Integer)
            }),
            Expires = DateTime.UtcNow.AddDays(90),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };

        return tokenHandler.WriteToken(tokenHandler.CreateToken(tokenDescriptor));
    }

    /// <summary>
    /// Rejestruje nowe konto zwykłego użytkownika (<c>Role = 3</c>) z hasłem zahaszowanym przez BCrypt
    /// oraz w ramach jednej transakcji zapisuje rekord akceptacji regulaminu i polityki prywatności z adresem IP pobranym po stronie serwera.
    /// </summary>
    /// <param name="request">Dane formularza rejestracyjnego zawierające imię, nazwisko, e-mail, hasło oraz opcjonalną parafię.</param>
    /// <returns>Komunikat potwierdzający utworzenie konta (200), kod 400 przy błędnych danych lub 500 przy błędzie bazy.</returns>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        string normalizedEmail = request.Username.Trim();
        if (await _context.Users.AnyAsync(u => u.Username == normalizedEmail))
        {
            return BadRequest("Użytkownik o tej nazwie już istnieje.");
        }

        if (request.Parish.HasValue && !await _context.Parishes.AnyAsync(p => p.Id == request.Parish.Value))
        {
            return BadRequest("Wybrana parafia nie istnieje.");
        }

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            string hashedPassword = BCrypt.Net.BCrypt.HashPassword(request.Password);
            var newUser = new User
            {
                Name = request.Name.Trim(),
                Surname = request.Surname.Trim(),
                Username = normalizedEmail,
                PasswordHash = hashedPassword,
                Parish = request.Parish,
                Role = 3
            };

            _context.Users.Add(newUser);
            await _context.SaveChangesAsync();

            string clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var consent = new UserConsent
            {
                UserId = newUser.Id,
                ConsentType = "terms_and_privacy",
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
            _logger.LogError(ex, "Błąd podczas rejestracji użytkownika {Email}.", normalizedEmail);
            return Problem(title: "Nie udało się utworzyć konta. Spróbuj ponownie później.", statusCode: 500);
        }
    }

    /// <summary>
    /// Weryfikuje na podstawie aktualnego stanu w bazie danych, czy zalogowany użytkownik
    /// należy do kadry zarządzającej (<c>Role &lt;= 2</c>) i posiada aktywną flagę uprawniającą do wysyłki powiadomień SMS.
    /// </summary>
    /// <returns>Obiekt JSON z polem logicznym <c>CanSend</c> (200), kod 401 przy braku tożsamości lub 404, gdy konto nie istnieje.</returns>
    [HttpGet("CheckSmsPermission")]
    public async Task<IActionResult> CheckSmsPermission()
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!int.TryParse(userIdStr, out int userId))
        {
            return Unauthorized();
        }

        var user = await _context.Users.FindAsync(userId);
        if (user == null)
        {
            return NotFound();
        }

        return Ok(new
        {
            CanSend = user.Role <= 2 && user.canSendSMS
        });
    }

    /// <summary>
    /// Porównuje hasło podane przez użytkownika z zapisanym w bazie danych skrótem kryptograficznym BCrypt.
    /// </summary>
    /// <param name="password">Hasło w postaci jawnej przesłane w żądaniu.</param>
    /// <param name="hash">Skrót hasła BCrypt pobrany z rekordu użytkownika w bazie danych.</param>
    /// <returns>Wartość <c>true</c>, jeżeli hasło jest zgodne ze skrótem; w przeciwnym razie <c>false</c>.</returns>
    private bool VerifyPassword(string password, string hash)
    {
        return BCrypt.Net.BCrypt.Verify(password, hash);
    }

    /// <summary>
    /// Aktualizuje podstawowe dane profilu zalogowanego użytkownika (imię, nazwisko, adres e-mail oraz opcjonalnie parafię),
    /// sprawdza unikalność nowego adresu e-mail i istnienie parafii, inkrementuje wersję sesji oraz zwraca nowy token JWT.
    /// </summary>
    /// <param name="request">Obiekt zawierający identyfikator edytowanego konta, nowe imię, nazwisko, adres e-mail oraz opcjonalnie ID parafii.</param>
    /// <returns>Nowy token JWT (200), kod 400 przy zajętym e-mailu lub nieprawidłowej parafii, 403 przy braku uprawnień, 401 bez autoryzacji lub 404, gdy brak użytkownika.</returns>
    [HttpPut("Edit")]
    public async Task<IActionResult> Edit([FromBody] EditRequest request)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
        {
            return Unauthorized();
        }

        if (request.id != userId)
        {
            return Forbid();
        }

        var user = await _context.Users.FindAsync(userId);
        if (user == null)
        {
            return NotFound();
        }

        string normalizedEmail = request.Email.Trim();
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            return BadRequest("Login lub adres e-mail jest wymagany.");
        }

        bool emailChanged = !string.Equals(normalizedEmail, user.Username, StringComparison.OrdinalIgnoreCase);
        if (user.Role != 0 && emailChanged && !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(normalizedEmail))
        {
            return BadRequest("Podaj poprawny adres e-mail.");
        }

        if (await _context.Users.AnyAsync(u => u.Username == normalizedEmail && u.Id != userId))
        {
            return BadRequest("Ten adres e-mail jest już przypisany do innego konta.");
        }

        if (request.Parish.HasValue && request.Parish.Value != user.Parish)
        {
            if (user.Role == 1)
            {
                return Forbid();
            }

            if (request.Parish.Value!=-1 && !await _context.Parishes.AnyAsync(p => p.Id == request.Parish.Value))
            {
                return BadRequest("Wybrana parafia nie istnieje.");
            }

            if (request.Parish.Value == -1)
                user.Parish = null;
            else
                user.Parish = request.Parish.Value;
        }

        user.Name = request.Name.Trim();
        user.Surname = request.Surname.Trim();
        user.Username = normalizedEmail;
        user.TokenVersion++;
        await _context.SaveChangesAsync();
        return Ok(new { Token = CreateToken(user) });
    }

    /// <summary>
    /// Zmienia hasło zalogowanego użytkownika na nowe po uprzednim zweryfikowaniu starego hasła.
    /// Nowe hasło jest zapisywane jako skrót BCrypt, a inkrementacja <c>TokenVersion</c> natychmiast unieważnia dotychczasowe sesje na innych urządzeniach.
    /// </summary>
    /// <param name="request">Obiekt zawierający identyfikator użytkownika, dotychczasowe hasło oraz nowe hasło.</param>
    /// <returns>Komunikat o zmianie hasła i odświeżony token JWT (200), kod 401 przy błędnym starym haśle, 403 przy niezgodnym ID lub 500 przy błędzie bazy.</returns>
    [EnableRateLimiting("auth")]
    [HttpPut("changePassword")]
    public async Task<IActionResult> ChangePassword([FromBody] EditPasswordRequest request)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
        {
            return Unauthorized();
        }

        if (request.Id != userId)
        {
            return Forbid();
        }

        var user = await _context.Users.FindAsync(userId);
        if (user == null || !VerifyPassword(request.OldPassword, user.PasswordHash))
        {
            return Unauthorized("Nieprawidłowe hasło");
        }

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            string hashedPassword = BCrypt.Net.BCrypt.HashPassword(request.NewPassword);
            user.PasswordHash = hashedPassword;
            user.TokenVersion++;
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(new
            {
                message = "Hasło zostało pomyślnie zmienione",
                Token = CreateToken(user)
            });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            _logger.LogError(ex, "Błąd podczas zmiany hasła użytkownika {UserId}.", userId);
            return Problem(title: "Nie udało się zmienić hasła. Spróbuj ponownie później.", statusCode: 500);
        }
    }

    /// <summary>
    /// Trwale usuwa konto aktualnie zalogowanego użytkownika wraz z powiązaniami w różach, zapisami zgód i anonimizacją autorstwa ogłoszeń
    /// po poprawnym potwierdzeniu operacji hasłem do konta.
    /// </summary>
    /// <param name="request">Obiekt zawierający identyfikator usuwanego konta oraz hasło potwierdzające tożsamość.</param>
    /// <returns>Komunikat o usunięciu konta (200), kod 400/401 przy błędnym haśle, 403 przy niezgodnym ID lub 500 w razie błędu.</returns>
    [HttpDelete("delete")]
    public async Task<IActionResult> DeleteAccount([FromBody] DeleteRequest request)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
        {
            return Unauthorized();
        }

        if (request == null || request.Id != userId)
        {
            return Forbid();
        }

        if (string.IsNullOrEmpty(request.Password))
        {
            return BadRequest("Hasło jest wymagane do usunięcia konta.");
        }

        var user = await _context.Users.FindAsync(userId);
        if (user == null || !VerifyPassword(request.Password, user.PasswordHash))
        {
            return Unauthorized("Nieprawidłowe hasło");
        }

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            // Usunięcie powiązanych zgód użytkownika (wraz z adresem IP)
            var userConsents = await _context.UserConsents
                .Where(c => c.UserId == userId)
                .ToListAsync();
            if (userConsents.Count > 0)
            {
                _context.UserConsents.RemoveRange(userConsents);
            }

            // Anonimizacja nazwiska autora w ogłoszeniach opublikowanych w różach użytkownika
            string fullName = $"{user.Name} {user.Surname}".Trim();
            if (!string.IsNullOrWhiteSpace(fullName))
            {
                var userRosaryIds = await _context.UsersRosary
                    .Where(ur => ur.UserId == userId)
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
            _logger.LogError(ex, "Błąd podczas usuwania konta użytkownika {UserId}.", userId);
            return Problem(title: "Nie udało się usunąć konta. Spróbuj ponownie później.", statusCode: 500);
        }
    }
}
