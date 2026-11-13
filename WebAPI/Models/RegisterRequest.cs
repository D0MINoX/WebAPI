namespace WebAPI.Models
{
    public class RegisterRequest
    {
        [System.ComponentModel.DataAnnotations.Required]
        public required string Name { get; set; }
        [System.ComponentModel.DataAnnotations.Required]
        public required string Surname { get; set; }
        [System.ComponentModel.DataAnnotations.Required]
        [System.ComponentModel.DataAnnotations.EmailAddress]
        public required string Username { get; set; }
        [System.ComponentModel.DataAnnotations.Required]
        public required string Password { get; set; }
        public  int Role { get; set; }
        public int? Parish { get; set; }
        public string UserIp { get; set; }
    }
}
