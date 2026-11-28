using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using System.Text;
using WebAPI.Data;

// Konfiguracja hosta i kolejki gniazd sieciowych Kestrel
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseSockets(options =>
{
    options.Backlog = 8192;
});

// Rejestracja kontrolerów oraz dokumentacji Swagger
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // Miejsce na dodatkową konfigurację Swaggera (np. komentarze XML)
});

// Pobranie ustawień i klucza podpisującego tokeny JWT
var jwtSettings = builder.Configuration.GetSection("JwtSettings");
var key = Encoding.ASCII.GetBytes(jwtSettings["SecretKey"]!);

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
        ValidateIssuer = false,
        ValidateAudience = false,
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

// Rejestracja kontekstu bazy danych MySQL
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString)));

// Konfiguracja polityki CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowAll");
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
