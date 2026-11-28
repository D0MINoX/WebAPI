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

            string configuredRoot = _configuration["AudioStorage:RootPath"] ?? "audio";
            string audioRoot = Path.IsPathRooted(configuredRoot)
                ? configuredRoot
                : Path.Combine(_env.ContentRootPath, configuredRoot);

            string filePath = Path.Combine(audioRoot, folderName, $"dzien_{date:D2}.mp3");
            if (!System.IO.File.Exists(filePath))
            {
                return NotFound("Brak nagrania audio dla wybranego dnia.");
            }

            Response.Headers.CacheControl = "public, max-age=2592000";
            return PhysicalFile(filePath, "audio/mpeg", enableRangeProcessing: true);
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
        /// Zapisuje fakt odmówienia modlitwy w danym dniu przez użytkownika,
        /// wywołując procedurę składowaną <c>RecordPrayer</c> w bazie danych MySQL.
        /// </summary>
        /// <param name="request">Obiekt zawierający identyfikator użytkownika (<c>UserId</c>) oraz datę ukończenia modlitwy (<c>Date</c>).</param>
        /// <returns>Komunikat potwierdzający rejestrację modlitwy (200), kod 400 dla nieprawidłowych danych lub 500 w razie błędu bazy.</returns>
        [AllowAnonymous]
        [HttpPost("RecordPrayer")]
        public async Task<IActionResult> RecordPrayer([FromBody] Record request)
        {
            if (request == null || request.UserId <= 0)
            {
                return BadRequest(new { message = "Nieprawidłowe dane użytkownika." });
            }

            try
            {
                using (var connection = new MySqlConnection(_connectionString))
                {
                    await connection.OpenAsync();

                    using (var command = new MySqlCommand("RecordPrayer", connection))
                    {
                        command.CommandType = CommandType.StoredProcedure;
                        command.Parameters.AddWithValue("p_UserId", request.UserId);
                        command.Parameters.AddWithValue("p_Date", request.Date.Date);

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
