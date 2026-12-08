using Microsoft.EntityFrameworkCore;
using WebApplication1.Models;
using WebApplication1.Models.Cinema;
using WebApplication1.Models.Mods;

namespace WebApplication1.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<User> Users { get; set; } = null!;
        public DbSet<AccessRule> AccessRules { get; set; } = null!;
        public DbSet<AppSetting> AppSettings { get; set; } = null!;
        public DbSet<AuditLog> AuditLogs { get; set; } = null!;
        public DbSet<UserActivityStat> UserActivityStats { get; set; } = null!;
        public DbSet<CalculationHistory> CalculationHistories { get; set; } = null!;
        public DbSet<ProjectTask> ProjectTasks { get; set; } = null!;
        public DbSet<MediaItem> MediaItems { get; set; } = null!;
        public DbSet<MediaAudioTrack> MediaAudioTracks { get; set; } = null!;
        public DbSet<MediaSubtitle> MediaSubtitles { get; set; } = null!;
        public DbSet<UserWatchlist> UserWatchlists { get; set; } = null!;
        public DbSet<WatchProgress> WatchProgresses { get; set; } = null!;
        public DbSet<MediaRoomRating> MediaRoomRatings { get; set; } = null!;
        public DbSet<GameMod> GameMods { get; set; } = null!;
        public DbSet<ModPurchase> ModPurchases { get; set; } = null!;
        public DbSet<ModReview> ModReviews { get; set; } = null!;
    }
}
