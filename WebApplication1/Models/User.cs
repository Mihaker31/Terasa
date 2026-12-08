namespace WebApplication1.Models
{
    public class User
    {
        public int Id { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
        public string Role { get; set; } = "User"; // Owner | Admin | User
        public bool CanAccessAdmin { get; set; } = false;
        public bool CanAccessBuilder3D { get; set; } = false;
        public bool IsBanned { get; set; } = false;
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        public List<CalculationHistory> Histories { get; set; } = new();
    }
}
