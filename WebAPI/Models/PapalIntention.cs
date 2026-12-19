using System.ComponentModel.DataAnnotations;

namespace WebAPI.Models
{
    public class PapalIntention
    {
        [Key]
        public int Id { get; set; }
        public string? Content { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }
}
