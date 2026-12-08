namespace WebApplication1.Models
{
    public class ProjectTask
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Stage { get; set; } = "Етап 1: База та безпека";
        public string Priority { get; set; } = "Середній";
        public bool IsCompleted { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }
}
