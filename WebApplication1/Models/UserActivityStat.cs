namespace WebApplication1.Models
{
    public class UserActivityStat
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public int WatchRoomsJoined { get; set; }
        public int VoiceJoins { get; set; }
        public int RouletteSwipes { get; set; }
        public int MomentsSaved { get; set; }
        public int RatingsSubmitted { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }
}
