using System.ComponentModel.DataAnnotations;

public class EditRequest
{
    public int id { get; set; }

    [Required]
    [MaxLength(100)]
    public required string Name { get; set; }

    [Required]
    [MaxLength(100)]
    public required string Surname { get; set; }

    [Required]
    [EmailAddress]
    [MaxLength(200)]
    public required string Email { get; set; }

    public int? Parish { get; set; }
}