using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using System.Data;
using WebAPI.Data;
using WebAPI.Models;

namespace WebAPI
{
    /// <summary>
    /// Kontroler udostępniający treści rozważań różańcowych na poszczególne dni cyklu,
    /// nagrania lektorskie w formacie MP3 oraz rejestrację odmówionej modlitwy.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class MeditationsController : ControllerBase
    {
        private static readonly Dictionary<string, string> MysteryAudioFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Zwiastowanie Najświętszej Maryi Pannie"] = "01_Zwiastowanie",
            ["Nawiedzenie św. Elżbiety"] = "02_Nawiedzenie",
            ["Narodzenie Pana Jezusa"] = "03_Narodzenie",
            ["Ofiarowanie Pana Jezusa w świątyni"] = "04_Ofiarowanie",
            ["Odnalezienie Pana Jezusa w świątyni"] = "05_Odnalezienie",
            ["Chrzest Pana Jezusa w Jordanie"] = "06_Chrzest_w_Jordanie",
            ["Objawienie się Pana Jezusa w Kanie Galilejskiej"] = "07_Kana_Galilejska",
            ["Głoszenie Królestwa Bożego i wzywanie do nawrócenia"] = "08_Gloszenie_Krolestwa",
            ["Przemienienie na górze Tabor"] = "09_Przemienienie_Tabor",
            ["Ustanowienie Eucharystii"] = "10_Ustanowienie_Eucharystii",
            ["Modlitwa Pana Jezusa w Ogrójcu"] = "11_Modlitwa_w_Ogrojcu",
            ["Biczowanie Pana Jezusa"] = "12_Biczowanie",
            ["Cierniem ukoronowanie Pana Jezusa"] = "13_Cierniem_ukoronowanie",
            ["Dźwiganie krzyża na Kalwarię"] = "14_Droga_krzyzowa",
            ["Ukrzyżowanie i śmierć Pana Jezusa"] = "15_Ukrzyzowanie",
            ["Zmartwychwstanie Pana Jezusa"] = "16_Zmartwychwstanie",
            ["Wniebowstąpienie Pana Jezusa"] = "17_Wniebowstapienie",
            ["Zesłanie Ducha Świętego"] = "18_Zeslanie_Ducha_Swietego",
            ["Wniebowzięcie Najświętszej Maryi Panny"] = "19_Wniebowziecie",
            ["Ukoronowanie Najświętszej Maryi Panny na Królową Nieba i Ziemi"] = "20_Ukoronowanie"
        };

        private const long MinAudioFileBytes = 1024;
        private const long MaxAudioFileBytes = 52_428_800; // 50 MB

        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly string _connectionString;
        private readonly ILogger<MeditationsController> _logger;
        private readonly IWebHostEnvironment _env;

        /// <summary>
        /// Inicjalizuje nową instancję kontrolera <see cref="MeditationsController"/>.
        /// </summary>
        /// <param name="context">Kontekst bazy danych Entity Framework Core udostępniający tabelę rozważań.</param>
        /// <param name="configuration">Konfiguracja aplikacji (m.in. ścieżka katalogu audio <c>AudioStorage:RootPath</c> i parametry połączenia MySQL).</param>
        /// <param name="logger">Rejestrator zdarzeń i błędów kontrolera.</param>
        /// <param name="env">Środowisko uruchomieniowe hosta wykorzystywane do wyznaczenia ścieżki głównej plików audio.</param>
        public MeditationsController(
            ApplicationDbContext context,
            IConfiguration configuration,
            ILogger<MeditationsController> logger,
            IWebHostEnvironment env)
        {
            _context = context;
            _configuration = configuration;
            _connectionString = _configuration.GetConnectionString("DefaultConnection")!;
            _logger = logger;
            _env = env;
        }

        /// <summary>
        /// Wyznacza bezwzględną ścieżkę bazową katalogu nagrań audio na podstawie klucza konfiguracji <c>AudioStorage:RootPath</c>
        /// (lub domyślnego podkatalogu <c>audio</c> w <see cref="IHostEnvironment.ContentRootPath"/>).
        /// </summary>
        /// <returns>Bezwzględna ścieżka do katalogu głównego przechowującego podfoldery tajemnic różańcowych.</returns>
        private string ResolveAudioRoot()
        {
            string configuredRoot = _configuration["AudioStorage:RootPath"] ?? "audio";
            return Path.IsPathRooted(configuredRoot)
                ? configuredRoot
                : Path.Combine(_env.ContentRootPath, configuredRoot);
        }

        /// <summary>
        /// Weryfikuje, czy początek strumienia przesyłanego pliku posiada poprawny nagłówek pliku MP3
        /// (znacznik metadanych <c>ID3</c> albo synchronizację ramki MPEG <c>0xFF 0xE0..0xFF</c>).
        /// </summary>
        /// <param name="stream">Otwarty strumień wejściowy przesłanego pliku audio.</param>
        /// <returns><c>true</c>, gdy nagłówek odpowiada plikowi MP3; w przeciwnym razie <c>false</c>.</returns>
        private static async Task<bool> HasValidMp3HeaderAsync(Stream stream)
        {
            byte[] header = new byte[3];
            int bytesRead = await stream.ReadAsync(header.AsMemory(0, 3));
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            if (bytesRead < 2)
            {
                return false;
            }

            bool hasId3Tag = bytesRead >= 3 && header[0] == 0x49 && header[1] == 0x44 && header[2] == 0x33;
            bool hasMpegFrameSync = header[0] == 0xFF && (header[1] & 0xE0) == 0xE0;
            return hasId3Tag || hasMpegFrameSync;
        }

        /// <summary>
        /// Strumieniuje bezpośrednio z dysku plik nagrania MP3 dla wskazanej tajemnicy różańcowej oraz numeru dnia.
        /// Obsługuje żądania zakresowe HTTP (<c>Range</c>) umożliwiające przewijanie audio oraz nagłówki pamięci podręcznej.
        /// </summary>
        /// <param name="date">Numer dnia rozważania: <c>0</c> dla wprowadzenia, <c>1–30</c> dla dni miesiąca, <c>31</c> dla dodatku.</param>
        /// <param name="title">Pełna nazwa tajemnicy różańcowej zgodna z białą listą <see cref="MysteryAudioFolders"/>.</param>
        /// <returns>Strumień pliku <c>audio/mpeg</c> (200/206), kod 400 dla błędnych parametrów lub 404, gdy brak tajemnicy bądź pliku MP3.</returns>
        [AllowAnonymous]
        [HttpGet("audio")]
        public IActionResult GetMeditationAudio([FromQuery] int date, [FromQuery] string title)
        {
            if (date < 0 || date > 31 || string.IsNullOrWhiteSpace(title))
            {
                return BadRequest("Nieprawidłowy dzień lub tytuł tajemnicy.");
            }

            if (!MysteryAudioFolders.TryGetValue(title.Trim(), out string? folderName))
            {
                return NotFound("Nieznana tajemnica różańcowa.");
            }

            string filePath = Path.Combine(ResolveAudioRoot(), folderName, $"dzien_{date:D2}.mp3");
            if (!System.IO.File.Exists(filePath))
            {
                return NotFound("Brak nagrania audio dla wybranego dnia.");
            }

            var fileInfo = new FileInfo(filePath);
            var lastModified = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
            var entityTag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
                $"\"{fileInfo.Length:x}-{fileInfo.LastWriteTimeUtc.Ticks:x}\"");

            Response.Headers.CacheControl = "public, max-age=3600, must-revalidate";
            return PhysicalFile(
                filePath,
                "audio/mpeg",
                lastModified: lastModified,
                entityTag: entityTag,
                enableRangeProcessing: true);
        }

        /// <summary>
        /// Strumieniuje z katalogu audio na serwerze nagranie MP3 dziesiątki różańca (<c>dziesiatka.mp3</c>).
        /// Obsługuje ETag, Last-Modified oraz żądania zakresowe HTTP (<c>Range</c>).
        /// </summary>
        [AllowAnonymous]
        [HttpGet("audio/rosary-decade")]
        public IActionResult GetRosaryDecadeAudio()
        {
            string filePath = Path.Combine(ResolveAudioRoot(), "dziesiatka.mp3");
            if (!System.IO.File.Exists(filePath))
            {
                return NotFound("Brak nagrania dziesiątki różańca na serwerze.");
            }

            var fileInfo = new FileInfo(filePath);
            var lastModified = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
            var entityTag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
                $"\"{fileInfo.Length:x}-{fileInfo.LastWriteTimeUtc.Ticks:x}\"");

            Response.Headers.CacheControl = "public, max-age=3600, must-revalidate";
            return PhysicalFile(
                filePath,
                "audio/mpeg",
                lastModified: lastModified,
                entityTag: entityTag,
                enableRangeProcessing: true);
        }

        /// <summary>
        /// Umożliwia administratorowi wgranie lub podmianę pliku <c>dziesiatka.mp3</c> w głównym katalogu audio serwera.
        /// </summary>
        [Authorize(Roles = "0")]
        [HttpPost("audio/rosary-decade/upload")]
        [RequestSizeLimit(MaxAudioFileBytes + 1_048_576)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxAudioFileBytes + 1_048_576)]
        public async Task<IActionResult> UploadRosaryDecadeAudio(IFormFile? file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest("Nie przesłano pliku audio.");
            }

            if (file.Length < MinAudioFileBytes || file.Length > MaxAudioFileBytes)
            {
                return BadRequest("Rozmiar pliku audio musi mieścić się w przedziale od 1 KB do 50 MB.");
            }

            string extension = Path.GetExtension(file.FileName);
            if (!string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Obsługiwane są wyłącznie pliki w formacie .mp3.");
            }

            string audioRoot = ResolveAudioRoot();
            Directory.CreateDirectory(audioRoot);

            string targetPath = Path.Combine(audioRoot, "dziesiatka.mp3");
            string tempPath = Path.Combine(audioRoot, $".dziesiatka.{Guid.NewGuid():N}.tmp");

            try
            {
                await using (var uploadStream = file.OpenReadStream())
                {
                    if (!await HasValidMp3HeaderAsync(uploadStream))
                    {
                        return BadRequest("Przesłany plik nie posiada poprawnego nagłówka MP3.");
                    }

                    await using var targetStream = System.IO.File.Create(tempPath);
                    await uploadStream.CopyToAsync(targetStream);
                }

                System.IO.File.Move(tempPath, targetPath, overwrite: true);
                var info = new FileInfo(targetPath);
                return Ok(new
                {
                    FileName = "dziesiatka.mp3",
                    SizeBytes = info.Length,
                    LastModifiedUtc = info.LastWriteTimeUtc
                });
            }
            catch (Exception ex)
            {
                if (System.IO.File.Exists(tempPath))
                {
                    try { System.IO.File.Delete(tempPath); } catch { }
                }

                _logger.LogError(ex, "Błąd zapisu pliku dziesiatka.mp3");
                return StatusCode(500, "Nie udało się zapisać pliku dziesiatka.mp3 na serwerze.");
            }
        }

        /// <summary>
        /// Zwraca zestawienie dostępności plików MP3 dla wszystkich 32 dni (0–31) wskazanej tajemnicy różańcowej na serwerze.
        /// Wykorzystywane przez panel administracyjny do podglądu obecnych nagrań, ich rozmiaru oraz daty ostatniej aktualizacji.
        /// </summary>
        /// <param name="title">Pełna nazwa tajemnicy różańcowej zgodna z białą listą <see cref="MysteryAudioFolders"/>.</param>
        /// <returns>Raport zawierający liczbę wgranych plików oraz szczegółowy status dla każdego dnia 0–31 (200) lub kod 400/404 przy błędnym tytule.</returns>
        [Authorize(Roles = "0")]
        [HttpGet("audio/status")]
        public IActionResult GetMysteryAudioStatus([FromQuery] string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return BadRequest("Tytuł tajemnicy jest wymagany.");
            }

            if (!MysteryAudioFolders.TryGetValue(title.Trim(), out string? folderName))
            {
                return NotFound("Nieznana tajemnica różańcowa.");
            }

            string mysteryDir = Path.Combine(ResolveAudioRoot(), folderName);
            var days = new List<object>(32);
            int uploadedCount = 0;

            for (int day = 0; day <= 31; day++)
            {
                string fileName = $"dzien_{day:D2}.mp3";
                string filePath = Path.Combine(mysteryDir, fileName);
                bool exists = System.IO.File.Exists(filePath);
                long sizeBytes = 0;
                DateTime? lastModifiedUtc = null;

                if (exists)
                {
                    var info = new FileInfo(filePath);
                    sizeBytes = info.Length;
                    lastModifiedUtc = info.LastWriteTimeUtc;
                    uploadedCount++;
                }

                days.Add(new
                {
                    Day = day,
                    FileName = fileName,
                    Exists = exists,
                    SizeBytes = sizeBytes,
                    LastModifiedUtc = lastModifiedUtc
                });
            }

            return Ok(new
            {
                Title = title.Trim(),
                FolderName = folderName,
                UploadedCount = uploadedCount,
                TotalCount = 32,
                Days = days
            });
        }

        /// <summary>
        /// Przyjmuje i atomowo zapisuje na serwerze nowe nagranie audio MP3 dla wybranej tajemnicy różańcowej oraz numeru dnia (0–31).
        /// Weryfikuje rolę administratora, poprawność nazwy tajemnicy, rozszerzenie oraz nagłówek binarny pliku MP3, a następnie podmienia docelowy plik <c>dzien_XX.mp3</c>.
        /// </summary>
        /// <param name="title">Pełna nazwa tajemnicy różańcowej zgodna z białą listą <see cref="MysteryAudioFolders"/>.</param>
        /// <param name="date">Numer dnia rozważania: <c>0</c> dla wprowadzenia, <c>1–30</c> dla dni miesiąca, <c>31</c> dla dodatku.</param>
        /// <param name="file">Przesyłany plik nagrania w formacie MP3 (maksymalnie 50 MB).</param>
        /// <returns>Podsumowanie zapisanego pliku (200), kod 400 przy niepoprawnych danych/formacie, 404 dla nieznanej tajemnicy lub 500 w razie błędu zapisu na dysku.</returns>
        [Authorize(Roles = "0")]
        [HttpPost("audio/upload")]
        [RequestSizeLimit(MaxAudioFileBytes + 1_048_576)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxAudioFileBytes + 1_048_576)]
        public async Task<IActionResult> UploadMeditationAudio(
            [FromForm] string title,
            [FromForm] int date,
            IFormFile? file)
        {
            if (date < 0 || date > 31 || string.IsNullOrWhiteSpace(title))
            {
                return BadRequest("Nieprawidłowy numer dnia (dozwolone 0–31) lub tytuł tajemnicy.");
            }

            if (!MysteryAudioFolders.TryGetValue(title.Trim(), out string? folderName))
            {
                return NotFound("Nieznana tajemnica różańcowa.");
            }

            if (file == null || file.Length == 0)
            {
                return BadRequest("Nie przesłano pliku audio.");
            }

            if (file.Length < MinAudioFileBytes || file.Length > MaxAudioFileBytes)
            {
                return BadRequest("Rozmiar pliku audio musi mieścić się w przedziale od 1 KB do 50 MB.");
            }

            string extension = Path.GetExtension(file.FileName);
            if (!string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Obsługiwane są wyłącznie pliki w formacie .mp3.");
            }

            if (!string.IsNullOrWhiteSpace(file.ContentType)
                && !string.Equals(file.ContentType, "audio/mpeg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(file.ContentType, "audio/mp3", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(file.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Nieobsługiwany typ MIME pliku. Wymagany jest plik MP3 (audio/mpeg).");
            }

            string mysteryDir = Path.Combine(ResolveAudioRoot(), folderName);
            string fileName = $"dzien_{date:D2}.mp3";
            string targetPath = Path.Combine(mysteryDir, fileName);
            string tempPath = Path.Combine(mysteryDir, $".{fileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                await using var inputStream = file.OpenReadStream();
                if (!await HasValidMp3HeaderAsync(inputStream))
                {
                    return BadRequest("Przesłany plik nie posiada poprawnego nagłówka MP3.");
                }

                Directory.CreateDirectory(mysteryDir);
                await using (var outputStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await inputStream.CopyToAsync(outputStream, HttpContext.RequestAborted);
                }

                System.IO.File.Move(tempPath, targetPath, overwrite: true);
                var savedInfo = new FileInfo(targetPath);

                _logger.LogInformation(
                    "Administrator wgrał nagranie audio {Folder}/{FileName} ({Size} B).",
                    folderName,
                    fileName,
                    savedInfo.Length);

                return Ok(new
                {
                    message = "Plik audio został pomyślnie zapisany na serwerze.",
                    title = title.Trim(),
                    date,
                    fileName,
                    sizeBytes = savedInfo.Length,
                    lastModifiedUtc = savedInfo.LastWriteTimeUtc
                });
            }
            catch (Exception ex)
            {
                try
                {
                    if (System.IO.File.Exists(tempPath))
                    {
                        System.IO.File.Delete(tempPath);
                    }
                }
                catch
                {
                }

                _logger.LogError(ex, "Nie udało się zapisać pliku audio {Folder}/{FileName}.", folderName, fileName);
                return Problem(title: "Nie udało się zapisać pliku audio na serwerze.", statusCode: 500);
            }
        }

        /// <summary>
        /// Wyszukuje w bazie danych treść rozważań dla podanej tajemnicy różańcowej.
        /// Gdy podano parametr <paramref name="date"/>, zwraca pojedynczy dzień; gdy parametr pominięto, zwraca wszystkie 32 wpisy (do trybu offline).
        /// </summary>
        /// <param name="date">Opcjonalny numer dnia (<c>0–31</c>). Pominięcie parametru powoduje pobranie pełnego zestawu dni dla danej tajemnicy.</param>
        /// <param name="title">Pełny tytuł tajemnicy różańcowej wyszukiwany bez rozróżniania wielkości liter.</param>
        /// <returns>Lista obiektów zawierających dzień, treść HTML oraz opcjonalny link (200), kod 400 bez tytułu lub 404, gdy brak wpisu.</returns>
        [AllowAnonymous]
        [HttpGet("search")]
        public async Task<IActionResult> GetMeditationByDateAndTitle([FromQuery] int? date, [FromQuery] string title)
        {
            if (string.IsNullOrEmpty(title))
            {
                return BadRequest("Tytuł (tajemnica) jest wymagany.");
            }

            var query = _context.Meditations
                .Where(m => m.Title.ToLower() == title.ToLower());

            if (date.HasValue)
            {
                var meditation = await query
                    .Select(m => new
                    {
                        m.Date,
                        m.Content,
                        m.Link
                    })
                    .Where(m => m.Date == date)
                    .FirstOrDefaultAsync();

                if (meditation == null)
                {
                    return NotFound("Brak rozważania na wybrany dzień.");
                }

                return Ok(new List<object> { meditation });
            }

            var allMeditations = await query
                .OrderBy(m => m.Date)
                .Select(m => new
                {
                    m.Date,
                    m.Content,
                    m.Link
                })
                .ToListAsync();

            return Ok(allMeditations);
        }

        /// <summary>
        /// Zapisuje fakt odmówienia modlitwy w danym dniu przez aktualnie zalogowanego użytkownika,
        /// wywołując procedurę składowaną <c>RecordPrayer</c> w bazie danych MySQL.
        /// Identyfikator użytkownika pochodzi wyłącznie z tokenu JWT.
        /// </summary>
        /// <param name="request">Obiekt zawierający datę ukończenia modlitwy (<c>Date</c>) oraz opcjonalnie własny identyfikator użytkownika.</param>
        /// <returns>Komunikat potwierdzający rejestrację modlitwy (200), kod 401 bez autoryzacji, 403 przy próbie zapisu dla innego konta lub 500 w razie błędu bazy.</returns>
        [Authorize]
        [HttpPost("RecordPrayer")]
        public async Task<IActionResult> RecordPrayer([FromBody] Record request)
        {
            if (!int.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out int actorId) || actorId <= 0)
            {
                return Unauthorized();
            }

            if (request == null)
            {
                return BadRequest(new { message = "Nieprawidłowe dane modlitwy." });
            }

            if (request.UserId > 0 && request.UserId != actorId)
            {
                return Forbid();
            }

            DateTime prayerDate = request.Date == default ? DateTime.UtcNow.Date : request.Date.Date;

            try
            {
                using (var connection = new MySqlConnection(_connectionString))
                {
                    await connection.OpenAsync();

                    using (var command = new MySqlCommand("RecordPrayer", connection))
                    {
                        command.CommandType = CommandType.StoredProcedure;
                        command.Parameters.AddWithValue("p_UserId", actorId);
                        command.Parameters.AddWithValue("p_Date", prayerDate);

                        await command.ExecuteNonQueryAsync();
                    }
                }

                return Ok(new { message = "Modlitwa została zarejestrowana." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Nie udało się zapisać modlitwy.");
                return Problem(title: "Nie udało się zapisać modlitwy.", statusCode: 500);
            }
        }
    }
}
