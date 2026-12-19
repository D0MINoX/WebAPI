using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;
using WebAPI.Data;

namespace WebAPI.Services
{
    /// <summary>
    /// Serwis wysyłki powiadomień push przez Firebase Cloud Messaging (FCM) dla Androida i iOS.
    /// Jeśli plik klucza konta serwisowego (<c>Firebase:CredentialsPath</c>) nie jest jeszcze skonfigurowany na serwerze,
    /// serwis działa w trybie bezpiecznym (no-op) i nie zakłóca zapisu wiadomości.
    /// </summary>
    public class PushNotificationService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<PushNotificationService> _logger;
        private readonly object _initLock = new();
        private bool _initialized;
        private bool _isEnabled;

        public PushNotificationService(
            IServiceScopeFactory scopeFactory,
            IConfiguration configuration,
            IWebHostEnvironment env,
            ILogger<PushNotificationService> logger)
        {
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _env = env;
            _logger = logger;
        }

        private bool EnsureInitialized()
        {
            if (_initialized)
            {
                return _isEnabled;
            }

            lock (_initLock)
            {
                if (_initialized)
                {
                    return _isEnabled;
                }

                _initialized = true;

                try
                {
                    if (FirebaseApp.DefaultInstance != null)
                    {
                        _isEnabled = true;
                        return true;
                    }

                    string? configuredPath = _configuration["Firebase:CredentialsPath"];
                    if (string.IsNullOrWhiteSpace(configuredPath))
                    {
                        configuredPath = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS");
                    }

                    if (string.IsNullOrWhiteSpace(configuredPath))
                    {
                        string defaultPath = Path.Combine(_env.ContentRootPath, "firebase-adminsdk.json");
                        if (File.Exists(defaultPath))
                        {
                            configuredPath = defaultPath;
                        }
                    }
                    else if (!Path.IsPathRooted(configuredPath))
                    {
                        configuredPath = Path.Combine(_env.ContentRootPath, configuredPath);
                    }

                    if (string.IsNullOrWhiteSpace(configuredPath) || !File.Exists(configuredPath))
                    {
                        _logger.LogInformation("Firebase Cloud Messaging nie jest jeszcze skonfigurowane (brak pliku firebase-adminsdk.json). Wysyłka push jest pomijana.");
                        _isEnabled = false;
                        return false;
                    }

                    FirebaseApp.Create(new AppOptions
                    {
                        Credential = GoogleCredential.FromFile(configuredPath)
                    });

                    _isEnabled = true;
                    _logger.LogInformation("Zainicjalizowano Firebase Cloud Messaging z pliku {Path}.", configuredPath);
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Nie udało się zainicjalizować Firebase Cloud Messaging.");
                    _isEnabled = false;
                    return false;
                }
            }
        }

        /// <summary>
        /// Wysyła powiadomienie push o nowej wiadomości w róży różańcowej do wszystkich zatwierdzonych członków tej róży (oprócz autora).
        /// Automatycznie usuwa z bazy tokeny odrzucone przez FCM jako nieważne lub odinstalowane.
        /// </summary>
        public async Task SendNewRosaryMessageAsync(
            int rosaryId,
            string rosaryName,
            string messageTitle,
            int authorUserId,
            CancellationToken cancellationToken = default)
        {
            if (!EnsureInitialized())
            {
                return;
            }

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                var tokens = await db.UserDeviceTokens
                    .AsNoTracking()
                    .Where(t => db.UsersRosary.Any(ur =>
                        ur.RosaryId == rosaryId &&
                        ur.isAuthorized &&
                        ur.UserId == t.UserId &&
                        ur.UserId != authorUserId))
                    .Select(t => t.Token)
                    .Distinct()
                    .ToListAsync(cancellationToken);

                if (tokens.Count == 0)
                {
                    return;
                }

                const string title = "Nowa wiadomość";

                string body = string.IsNullOrWhiteSpace(messageTitle)
                    ? "Otwórz aplikację, aby przeczytać ogłoszenie."
                    : messageTitle.Trim();

                if (body.Length > 140)
                {
                    body = body.Substring(0, 137) + "...";
                }

                var data = new Dictionary<string, string>
                {
                    ["type"] = "rosary_message",
                    ["rosaryId"] = rosaryId.ToString(),
                    ["rosaryName"] = rosaryName ?? string.Empty,
                    ["title"] = title,
                    ["body"] = body
                };

                await SendMulticastAndCleanupAsync(db, tokens, title, body, data, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd podczas wysyłki powiadomienia push dla róży {RosaryId}.", rosaryId);
            }
        }

        /// <summary>
        /// Wysyła powiadomienie push o nowej wiadomości na czacie zelatorów głównych i administratorów
        /// do wszystkich użytkowników z rolą 0 (Administrator) lub 1 (Zelator główny) poza autorem.
        /// </summary>
        public async Task SendLeaderChatMessageAsync(
            int messageId,
            string authorName,
            string messageBody,
            int authorUserId,
            CancellationToken cancellationToken = default)
        {
            if (!EnsureInitialized())
            {
                return;
            }

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                var tokens = await db.UserDeviceTokens
                    .AsNoTracking()
                    .Where(t => db.Users.Any(u =>
                        u.Id == t.UserId &&
                        u.Id != authorUserId &&
                        (u.Role == 0 || u.Role == 1)))
                    .Select(t => t.Token)
                    .Distinct()
                    .ToListAsync(cancellationToken);

                if (tokens.Count == 0)
                {
                    return;
                }

                const string title = "Czat zelatorów";

                string cleanBody = (messageBody ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                string sender = string.IsNullOrWhiteSpace(authorName) ? "Użytkownik" : authorName.Trim();
                string body = string.IsNullOrWhiteSpace(cleanBody)
                    ? $"{sender} wysłał(a) nową wiadomość."
                    : $"{sender}: {cleanBody}";

                if (body.Length > 140)
                {
                    body = body.Substring(0, 137) + "...";
                }

                var data = new Dictionary<string, string>
                {
                    ["type"] = "leader_chat",
                    ["messageId"] = messageId.ToString(),
                    ["title"] = title,
                    ["body"] = body
                };

                await SendMulticastAndCleanupAsync(db, tokens, title, body, data, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd podczas wysyłki powiadomienia push dla czatu zelatorów (wiadomość {MessageId}).", messageId);
            }
        }

        private static async Task SendMulticastAndCleanupAsync(
            ApplicationDbContext db,
            List<string> tokens,
            string title,
            string body,
            Dictionary<string, string> data,
            CancellationToken cancellationToken)
        {
            var sentAtUtc = DateTime.UtcNow;
            var invalidTokens = new List<string>();
            const int batchSize = 500;

            for (int offset = 0; offset < tokens.Count; offset += batchSize)
            {
                var batch = tokens.Skip(offset).Take(batchSize).ToList();
                var multicast = new MulticastMessage
                {
                    Tokens = batch,
                    Notification = new Notification
                    {
                        Title = title,
                        Body = body
                    },
                    Data = data,
                    Android = new AndroidConfig
                    {
                        Priority = Priority.High,
                        Notification = new AndroidNotification
                        {
                            ChannelId = "rosary_messages",
                            Sound = "default",
                            EventTimestamp = sentAtUtc
                        }
                    },
                    Apns = new ApnsConfig
                    {
                        Aps = new Aps
                        {
                            Sound = "default"
                        }
                    }
                };

                var response = await FirebaseMessaging.DefaultInstance.SendEachForMulticastAsync(multicast, cancellationToken);
                if (response.FailureCount > 0)
                {
                    for (int i = 0; i < response.Responses.Count; i++)
                    {
                        var sendResp = response.Responses[i];
                        if (!sendResp.IsSuccess && sendResp.Exception is FirebaseMessagingException fmEx)
                        {
                            if (fmEx.MessagingErrorCode == MessagingErrorCode.Unregistered ||
                                fmEx.MessagingErrorCode == MessagingErrorCode.InvalidArgument)
                            {
                                invalidTokens.Add(batch[i]);
                            }
                        }
                    }
                }
            }

            if (invalidTokens.Count > 0)
            {
                var staleRows = await db.UserDeviceTokens
                    .Where(t => invalidTokens.Contains(t.Token))
                    .ToListAsync(cancellationToken);

                if (staleRows.Count > 0)
                {
                    db.UserDeviceTokens.RemoveRange(staleRows);
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
        }
    }
}
