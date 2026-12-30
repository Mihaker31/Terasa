namespace WebApplication1.Models
{
    public class UserLoginHistory
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public string IpAddress { get; set; } = string.Empty;
        public string DeviceLabel { get; set; } = string.Empty;
        public string UserAgent { get; set; } = string.Empty;
        public bool Success { get; set; } = true;
        public string Reason { get; set; } = string.Empty;
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
