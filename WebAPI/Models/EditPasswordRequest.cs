using System.ComponentModel.DataAnnotations;

public class EditPasswordRequest
{
    public int Id { get; set; }

    [Required]
    public required string OldPassword { get; set; }

    [Required]
    [MinLength(8, ErrorMessage = "Nowe hasło musi mieć co najmniej 8 znaków.")]
    [MaxLength(72, ErrorMessage = "Nowe hasło może mieć maksymalnie 72 znaki.")]
    public required string NewPassword { get; set; }
}