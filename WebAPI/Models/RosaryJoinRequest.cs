namespace WebAPI.Models
{
    public class RosaryJoinRequest
    {
        public required int UserId { get; set; }
        public required int RosaryId { get; set; }
    }
}
