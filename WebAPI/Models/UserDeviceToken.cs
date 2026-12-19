using System.ComponentModel.DataAnnotations;

namespace WebAPI.Models
{
    public class UserDeviceToken
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public string Token { get; set; } = string.Empty;
        public string Platform { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; }

        public virtual User? User { get; set; }
    }
}
