namespace WebAPI.Models
{
    public class UpdateUserRequest
    {
        public int Id { get; set; }
        [System.ComponentModel.DataAnnotations.Range(0, 4)]
        public required int Role { get; set; }
        public bool CanSendSMS { get; set; }
    }
}
