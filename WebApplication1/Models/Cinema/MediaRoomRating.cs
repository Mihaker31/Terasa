namespace WebApplication1.Models.Cinema
{
    public class MediaRoomRating
    {
        public int Id { get; set; }
        public int MediaItemId { get; set; }
        public int UserId { get; set; }
        public int Score { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }
}
