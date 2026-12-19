using System.ComponentModel.DataAnnotations;

namespace WebAPI.Models
{
    public class ParishIntention
    {
        [Key]
        public int Id { get; set; }
        public int ParishId { get; set; }
        public int Month { get; set; }
        public string? Content { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public Parish? Parish { get; set; }
    }
}
