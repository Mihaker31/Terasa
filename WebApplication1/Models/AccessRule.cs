namespace WebApplication1.Models
{
    public class AccessRule
    {
        public int Id { get; set; }
        public string Identifier { get; set; } = string.Empty;
        public string IdentifierType { get; set; } = "Email"; // Email | Phone
        public bool AllowAdmin { get; set; } = false;
        public bool AllowBuilder3D { get; set; } = false;
        public bool BlockSite { get; set; } = false;
        public string Note { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }
}
