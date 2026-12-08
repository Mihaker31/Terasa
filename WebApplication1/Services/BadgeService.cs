using Microsoft.EntityFrameworkCore;
using WebApplication1.Data;
using WebApplication1.Models;

namespace WebApplication1.Services
{
    public record BadgeInfo(
        string Id,
        string Icon,
        string Title,
        string Description,
        string Tone,
        bool Earned,
        int Current,
        int Target);

    public class BadgeService
    {
        public async Task<UserActivityStat> IncrementActivityAsync(
            AppDbContext db,
            int userId,
            int watchRooms = 0,
            int voiceJoins = 0,
            int rouletteSwipes = 0,
            int momentsSaved = 0,
            int ratingsSubmitted = 0)
        {
            var stat = await db.UserActivityStats.FirstOrDefaultAsync(x => x.UserId == userId);
            if (stat == null)
            {
                stat = new UserActivityStat { UserId = userId, UpdatedAt = DateTime.Now };
                db.UserActivityStats.Add(stat);
            }

            stat.WatchRoomsJoined += watchRooms;
            stat.VoiceJoins += voiceJoins;
            stat.RouletteSwipes += rouletteSwipes;
            stat.MomentsSaved += momentsSaved;
            stat.RatingsSubmitted += ratingsSubmitted;
            stat.UpdatedAt = DateTime.Now;

            await db.SaveChangesAsync();
            return stat;
        }

        public async Task<(List<BadgeInfo> Badges, BadgeInfo? TopBadge, object ActivitySummary)> ComputeUserBadgesAsync(
            AppDbContext db,
            User user,
            AccessDecision decision)
        {
            int uid = user.Id;
            var stat = await db.UserActivityStats.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == uid)
                       ?? new UserActivityStat { UserId = uid };

            int watchProgressCount = await db.WatchProgresses.CountAsync(w => w.UserId == uid);
            int approvedModsCount = await db.GameMods.CountAsync(m => m.AuthorUserId == uid && m.IsApproved);

            var list = BuildBadgeList(
                isOwner: decision.IsOwner,
                isAdmin: decision.CanAccessAdmin,
                watchActivity: stat.WatchRoomsJoined + watchProgressCount,
                voiceJoins: stat.VoiceJoins,
                rouletteSwipes: stat.RouletteSwipes,
                momentsSaved: stat.MomentsSaved,
                ratingsAndReviews: stat.RatingsSubmitted,
                approvedMods: approvedModsCount);

            var top = list.FirstOrDefault(b => b.Earned);
            var summary = new
            {
                watchRoomsJoined = stat.WatchRoomsJoined,
                voiceJoins = stat.VoiceJoins,
                rouletteSwipes = stat.RouletteSwipes,
                momentsSaved = stat.MomentsSaved,
                ratingsSubmitted = stat.RatingsSubmitted,
                earnedCount = list.Count(b => b.Earned),
                totalCount = list.Count
            };

            return (list, top, summary);
        }

        public static List<BadgeInfo> BuildBadgeList(
            bool isOwner,
            bool isAdmin,
            int watchActivity,
            int voiceJoins,
            int rouletteSwipes,
            int momentsSaved,
            int ratingsAndReviews,
            int approvedMods)
        {
            var badges = new List<BadgeInfo>();

            if (isOwner)
            {
                badges.Add(new BadgeInfo("founder", "👑", "Засновник", "Власник платформи Terasa", "amber", true, 1, 1));
            }
            else if (isAdmin)
            {
                badges.Add(new BadgeInfo("moderator", "🛡", "Модератор", "Адміністратор платформи", "amber", true, 1, 1));
            }

            badges.Add(new BadgeInfo(
                "cinema_lover", "🎬", "Кіноман",
                "Перегляньте або приєднайтесь до 3 кіносеансів",
                "rose", watchActivity >= 3, Math.Min(watchActivity, 3), 3));

            badges.Add(new BadgeInfo(
                "voice_soul", "🎙", "Душа компанії",
                "Зайдіть у голосовий чат Watch Together 2 рази",
                "green", voiceJoins >= 2, Math.Min(voiceJoins, 2), 2));

            badges.Add(new BadgeInfo(
                "roulette_master", "🎲", "Майстер рулетки",
                "Зробіть 3 свайпи у сліпій рулетці Movie Tinder",
                "rose", rouletteSwipes >= 3, Math.Min(rouletteSwipes, 3), 3));

            badges.Add(new BadgeInfo(
                "moment_director", "📸", "Режисер моментів",
                "Збережіть яскравий момент під час спільного перегляду",
                "amber", momentsSaved >= 1, Math.Min(momentsSaved, 1), 1));

            badges.Add(new BadgeInfo(
                "critic", "⭐", "Кінокритик",
                "Поставте оцінку фільму в кімнаті або залиште відгук",
                "amber", ratingsAndReviews >= 1, Math.Min(ratingsAndReviews, 1), 1));

            badges.Add(new BadgeInfo(
                "modmaker", "🧩", "Модмейкер",
                "Опублікуйте власний мод у каталозі ігор",
                "gray", approvedMods >= 1, Math.Min(approvedMods, 1), 1));

            return badges;
        }
    }
}
