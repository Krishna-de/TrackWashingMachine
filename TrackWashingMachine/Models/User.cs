namespace TrackWashingMachine.Models;

public class User
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Apartment { get; set; } = "";
    public bool IsAdmin { get; set; }
    public DateTime? CreatedAt { get; set; }
    public bool IsArchived { get; set; }
    public DateTime? ArchivedAt { get; set; }
}
