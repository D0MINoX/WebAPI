using System.ComponentModel.DataAnnotations;

namespace WebAPI.Models
{
    public class ExternalMemberRequest
    {
        [Required]
        [MaxLength(100)]
        public required string FirstName { get; set; }

        [Required]
        [MaxLength(100)]
        public required string LastName { get; set; }

        [Required]
        [MaxLength(32)]
        public required string PhoneNumber { get; set; }

        public int RosaryId { get; set; }

        /// <summary>
        /// Pole opcjonalne zachowane dla kompatybilności wstecznej — serwer zapisuje adres IP z bieżącego żądania HTTP.
        /// </summary>
        public string? UserIp { get; set; }
    }
}
