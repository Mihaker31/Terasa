namespace WebApplication1.Models
{
    public class CalculationHistory
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public string Equation { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public User? User { get; set; }
    }
}
