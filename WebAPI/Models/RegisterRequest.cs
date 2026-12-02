using System.ComponentModel.DataAnnotations;

namespace WebAPI.Models
{
    public class RegisterRequest
    {
        [Required]
        [MaxLength(100)]
        public required string Name { get; set; }

        [Required]
        [MaxLength(100)]
        public required string Surname { get; set; }

        [Required]
        [EmailAddress]
        [MaxLength(200)]
        public required string Username { get; set; }

        [Required]
        [MinLength(8, ErrorMessage = "Hasło musi mieć co najmniej 8 znaków.")]
        [MaxLength(72, ErrorMessage = "Hasło może mieć maksymalnie 72 znaki.")]
        public required string Password { get; set; }

        public int? Parish { get; set; }

        /// <summary>
        /// Pole zachowane dla kompatybilności ze starszymi klientami — serwer pobiera adres IP bezpośrednio z połączenia HTTP.
        /// </summary>
        public string? UserIp { get; set; }
    }
}
