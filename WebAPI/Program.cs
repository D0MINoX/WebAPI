using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using WebAPI.Data;
using WebAPI.Services;

// Konfiguracja hosta i kolejki gniazd sieciowych Kestrel
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseSockets(options =>
{
    options.Backlog = 8192;
});

// Rejestracja kontrolerów oraz dokumentacji Swagger
builder.Services.AddControllers();
builder.Services.AddSingleton<PushNotificationService>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // Miejsce na dodatkową konfigurację Swaggera (np. komentarze XML)
});

// Obsługa nagłówków przekierowywanych przez reverse proxy (dla poprawnego rozpoznawania IP klienta i HTTPS)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 2;
});

// Pobranie ustawień i klucza podpisującego tokeny JWT
var jwtSettings = builder.Configuration.GetSection("JwtSettings");
var secretKey = jwtSettings["SecretKey"]
    ?? throw new InvalidOperationException("Brak konfiguracji JwtSettings:SecretKey.");
var key = Encoding.UTF8.GetBytes(secretKey);
var jwtIssuer = string.IsNullOrWhiteSpace(jwtSettings["Issuer"]) ? "https://api.rosaryapi.pl" : jwtSettings["Issuer"]!;
var jwtAudience = string.IsNullOrWhiteSpace(jwtSettings["Audience"]) ? "com.sbakapps.rozancowyszlak" : jwtSettings["Audience"]!;

// Konfiguracja uwierzytelniania opartego o tokeny JWT Bearer
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = true,
        ValidIssuer = jwtIssuer,
        ValidateAudience = true,
        ValidAudience = jwtAudience,
        RequireExpirationTime = true,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero
    };

    options.Events = new JwtBearerEvents
    {
        // Weryfikuje czy rola oraz wersja tokenu użytkownika nadal zgadzają się ze stanem w bazie danych
        OnTokenValidated = async context =>
        {
            var claims = context.Principal!;
            if (!int.TryParse(claims.FindFirstValue(ClaimTypes.NameIdentifier), out int userId)
                || !int.TryParse(claims.FindFirstValue(ClaimTypes.Role), out int role)
                || !int.TryParse(claims.FindFirstValue(AuthController.TokenVersionClaim), out int version))
            {
                context.Fail("Invalid session.");
                return;
            }

            var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
            var current = await db.Users
                .Where(user => user.Id == userId)
                .Select(user => new { user.Role, user.TokenVersion })
                .SingleOrDefaultAsync(context.HttpContext.RequestAborted);

            if (current == null || current.Role != role || current.TokenVersion != version)
            {
                context.Fail("Session no longer valid.");
            }
        },
        // Zwraca ujednoliconą odpowiedź JSON dla niezalogowanych żądań (401)
        OnChallenge = context =>
        {
            context.HandleResponse();
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json; charset=utf-8";
            return context.Response.WriteAsync("{\"message\":\"Błąd dostępu (401) - wymagane logowanie.\"}");
        },
        // Zwraca ujednoliconą odpowiedź JSON w przypadku braku wymaganych uprawnień (403)
        OnForbidden = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json; charset=utf-8";
            return context.Response.WriteAsync("{\"message\":\"Błąd dostępu (403) - brak uprawnień.\"}");
        }
    };
});

// Domyślna polityka autoryzacji wymagająca zalogowanego użytkownika dla wszystkich endpointów bez [AllowAnonymous]
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// Ograniczanie liczby żądań (Rate Limiting) chroniące przed brute-force i zalewaniem endpointów publicznych
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(
            "{\"message\":\"Zbyt wiele żądań. Spróbuj ponownie za chwilę.\"}",
            cancellationToken);
    };

    static string GetClientIp(HttpContext httpContext)
    {
        string? cfIp = httpContext.Request.Headers["CF-Connecting-IP"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrEmpty(cfIp) && IPAddress.TryParse(cfIp, out var parsedIp))
        {
            return parsedIp.ToString();
        }

        return httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        string clientIp = GetClientIp(httpContext);
        return RateLimitPartition.GetFixedWindowLimiter(clientIp, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    options.AddPolicy("auth", httpContext =>
    {
        string clientIp = GetClientIp(httpContext);
        return RateLimitPartition.GetFixedWindowLimiter($"auth:{clientIp}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 15,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    options.AddPolicy("public_submit", httpContext =>
    {
        string clientIp = GetClientIp(httpContext);
        return RateLimitPartition.GetFixedWindowLimiter($"submit:{clientIp}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

// Rejestracja kontekstu bazy danych MySQL
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString)));

// Konfiguracja zawężonej polityki CORS dla dozwolonych domen webowych (aplikacje mobilne natywne nie podlegają CORS)
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
if (allowedOrigins == null || allowedOrigins.Length == 0)
{
    allowedOrigins = ["https://info.rosaryapi.pl", "https://api.rosaryapi.pl", "https://rosaryapi.pl"];
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("RestrictedOrigins", policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

var app = builder.Build();

app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    // Globalna obsługa nieprzechwyconych wyjątków bez ujawniania szczegółów wewnętrznych
    app.UseExceptionHandler(errorApp =>
    {
        errorApp.Run(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("{\"message\":\"Wystąpił nieoczekiwany błąd serwera.\"}");
        });
    });
    // HTTPS jest wymuszane po stronie Cloudflare Tunnel; Kestrel nasłuchuje lokalnie na 127.0.0.1:5000
    app.UseHsts();
}

// Podstawowe nagłówki bezpieczeństwa HTTP
app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});

app.UseCors("RestrictedOrigins");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// Bezpieczne, idempotentne dodanie kolumny Intentions w tabeli Parishes, jeśli jeszcze nie istnieje.
try
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    using var conn = db.Database.GetDbConnection();
    await conn.OpenAsync();
    using var checkCmd = conn.CreateCommand();
    checkCmd.CommandText = @"
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'Parishes'
          AND COLUMN_NAME = 'Intentions';";
    var existsObj = await checkCmd.ExecuteScalarAsync();
    if (Convert.ToInt32(existsObj) == 0)
    {
        using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = "ALTER TABLE Parishes ADD COLUMN Intentions LONGTEXT NULL;";
        await alterCmd.ExecuteNonQueryAsync();
    }

    using var papalTableCmd = conn.CreateCommand();
    papalTableCmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS PapalIntentions (
            Id INT PRIMARY KEY,
            Content LONGTEXT NULL,
            UpdatedAt DATETIME NULL
        );";
    await papalTableCmd.ExecuteNonQueryAsync();

    using var parishIntentionsCmd = conn.CreateCommand();
    parishIntentionsCmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS ParishIntentions (
            Id INT AUTO_INCREMENT PRIMARY KEY,
            ParishId INT NOT NULL,
            Month INT NOT NULL,
            Content LONGTEXT NULL,
            UpdatedAt DATETIME NULL,
            UNIQUE KEY UX_ParishIntentions_Parish_Month (ParishId, Month),
            CONSTRAINT FK_ParishIntentions_Parishes FOREIGN KEY (ParishId) REFERENCES Parishes(Id) ON DELETE CASCADE
        );";
    await parishIntentionsCmd.ExecuteNonQueryAsync();

    using var tokensTableCmd = conn.CreateCommand();
    tokensTableCmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS UserDeviceTokens (
            Id INT AUTO_INCREMENT PRIMARY KEY,
            UserId INT NOT NULL,
            Token VARCHAR(512) NOT NULL,
            Platform VARCHAR(32) NOT NULL,
            UpdatedAt DATETIME NOT NULL,
            UNIQUE KEY UX_UserDeviceTokens_Token (Token),
            KEY IX_UserDeviceTokens_UserId (UserId),
            CONSTRAINT FK_UserDeviceTokens_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
        );";
    await tokensTableCmd.ExecuteNonQueryAsync();

    using var leaderChatTableCmd = conn.CreateCommand();
    leaderChatTableCmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS LeaderChatMessages (
            Id INT AUTO_INCREMENT PRIMARY KEY,
            AuthorUserId INT NOT NULL,
            AuthorName VARCHAR(200) NOT NULL,
            AuthorRole INT NOT NULL,
            ParishName VARCHAR(255) NULL,
            MessageBody LONGTEXT NOT NULL,
            CreatedAt DATETIME NOT NULL,
            KEY IX_LeaderChatMessages_CreatedAt (CreatedAt)
        );";
    await leaderChatTableCmd.ExecuteNonQueryAsync();
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Nie udało się automatycznie zweryfikować schematu intencji w bazie danych.");
}

app.Run();
