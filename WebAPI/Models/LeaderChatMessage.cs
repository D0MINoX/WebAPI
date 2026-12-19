namespace WebAPI.Models
{
    /// <summary>
    /// Wiadomość na wspólnym czacie dla zelatorów głównych (rola 1) oraz administratorów (rola 0).
    /// </summary>
    public class LeaderChatMessage
    {
        public int Id { get; set; }
        public int AuthorUserId { get; set; }
        public string AuthorName { get; set; } = string.Empty;
        public int AuthorRole { get; set; }
        public string? ParishName { get; set; }
        public string MessageBody { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }
}
