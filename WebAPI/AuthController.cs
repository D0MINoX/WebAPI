using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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

    /// <summary>
    /// Inicjalizuje nową instancję kontrolera <see cref="AuthController"/>.
    /// </summary>
    /// <param name="context">Kontekst bazy danych Entity Framework Core służący do dostępu do tabel użytkowników i zgód.</param>
    /// <param name="configuration">Konfiguracja aplikacji udostępniająca m.in. klucz podpisu JWT (<c>JwtSettings:SecretKey</c>).</param>
    public AuthController(ApplicationDbContext context, IConfiguration configuration)
    {
        _context = context;
        _configuration = configuration;
    }

    /// <summary>
    /// Uwierzytelnia użytkownika na podstawie adresu e-mail (loginu) i hasła,
    /// weryfikując skrót BCrypt oraz zwracając podpisany token JWT do autoryzacji kolejnych zapytań.
    /// </summary>
    /// <param name="request">Dane logowania obejmujące nazwę użytkownika (<c>Username</c>) oraz hasło w postaci jawnej.</param>
    /// <returns>Obiekt JSON z wygenerowanym tokenem JWT (200) lub kod 401 w przypadku błędnego loginu bądź hasła.</returns>
    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Username == request.Username);

        if (user == null || !VerifyPassword(request.Password, user.PasswordHash))
        {
            return Unauthorized("Nieprawidłowy login lub hasło");
        }

        return Ok(new { Token = CreateToken(user) });
    }

    /// <summary>
    /// Tworzy i podpisuje algorytmem HMAC-SHA256 token JWT ważny przez 1 rok,
    /// umieszczając w nim imię i nazwisko, identyfikator, rolę, e-mail oraz numer wersji sesji (<c>token_version</c>).
    /// </summary>
    /// <param name="user">Encja zalogowanego użytkownika, dla którego generowany jest token dostępowy.</param>
    /// <returns>Zserializowany ciąg znaków reprezentujący token JWT Bearer.</returns>
    private string CreateToken(User user)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = Encoding.ASCII.GetBytes(_configuration["JwtSettings:SecretKey"]!);

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, user.Name + " " + user.Surname),
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Role, user.Role.ToString()),
                new Claim(ClaimTypes.Email, user.Username),
                new Claim(TokenVersionClaim, user.TokenVersion.ToString(), ClaimValueTypes.Integer)
            }),
            Expires = DateTime.UtcNow.AddYears(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };

        return tokenHandler.WriteToken(tokenHandler.CreateToken(tokenDescriptor));
    }

    /// <summary>
    /// Rejestruje nowe konto zwykłego użytkownika (<c>Role = 3</c>) z hasłem zahaszowanym przez BCrypt
    /// oraz w ramach jednej transakcji zapisuje rekord akceptacji regulaminu i polityki prywatności.
    /// </summary>
    /// <param name="request">Dane formularza rejestracyjnego zawierające imię, nazwisko, e-mail, hasło, opcjonalną parafię i adres IP.</param>
    /// <returns>Komunikat potwierdzający utworzenie konta (200), kod 400 gdy e-mail jest już zajęty lub 500 przy błędzie bazy.</returns>
    [AllowAnonymous]
    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        if (await _context.Users.AnyAsync(u => u.Username == request.Username))
        {
            return BadRequest("Użytkownik o tej nazwie już istnieje.");
        }

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            string hashedPassword = BCrypt.Net.BCrypt.HashPassword(request.Password);
            var newUser = new User
            {
                Name = request.Name,
                Surname = request.Surname,
                Username = request.Username,
                PasswordHash = hashedPassword,
                Parish = request.Parish,
                Role = 3
            };

            _context.Users.Add(newUser);
            await _context.SaveChangesAsync();

            var consent = new UserConsent
            {
                UserId = newUser.Id,
                ConsentType = "terms_and_privacy",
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
            return StatusCode(500, $"Błąd: {ex.Message} | Inner: {ex.InnerException?.Message}");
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
    /// Aktualizuje podstawowe dane profilu zalogowanego użytkownika (imię, nazwisko, adres e-mail)
    /// i zwraca nowo wygenerowany token JWT zawierający zaktualizowane oświadczenia.
    /// </summary>
    /// <param name="request">Obiekt zawierający identyfikator edytowanego konta oraz nowe imię, nazwisko i adres e-mail.</param>
    /// <returns>Nowy token JWT (200), kod 403 przy próbie edycji cudzego konta, 401 bez autoryzacji lub 404, gdy brak użytkownika.</returns>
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

        user.Name = request.Name;
        user.Surname = request.Surname;
        user.Username = request.Email;
        await _context.SaveChangesAsync();
        return Ok(new { Token = CreateToken(user) });
    }

    /// <summary>
    /// Zmienia hasło zalogowanego użytkownika na nowe po uprzednim zweryfikowaniu starego hasła.
    /// Nowe hasło jest zapisywane w bazie danych wyłącznie w postaci skrótu BCrypt.
    /// </summary>
    /// <param name="request">Obiekt zawierający identyfikator użytkownika, dotychczasowe hasło oraz nowe hasło.</param>
    /// <returns>Komunikat o zmianie hasła (200), kod 401 przy błędnym starym haśle, 403 przy niezgodnym ID lub 500 przy błędzie bazy.</returns>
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
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(new { message = "Hasło zostało pomyślnie zmienione" });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            return StatusCode(500, $"Błąd: {ex.Message} | Inner: {ex.InnerException?.Message}");
        }
    }

    /// <summary>
    /// Trwale usuwa konto aktualnie zalogowanego użytkownika wraz z kaskadowymi powiązaniami w różach
    /// po poprawnym potwierdzeniu operacji hasłem do konta.
    /// </summary>
    /// <param name="request">Obiekt zawierający identyfikator usuwanego konta oraz hasło potwierdzające tożsamość.</param>
    /// <returns>Komunikat o usunięciu konta (200), kod 401 przy błędnym haśle, 403 przy niezgodnym ID lub 500 w razie błędu.</returns>
    [HttpDelete("delete")]
    public async Task<IActionResult> DeleteAccount([FromBody] DeleteRequest request)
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
        if (user == null || !VerifyPassword(request.Password, user.PasswordHash))
        {
            return Unauthorized("Nieprawidłowe hasło");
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
