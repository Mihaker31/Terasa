using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using WebApplication1.Data;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class SearchController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly WatchPartyStore _watchStore;
        private readonly IMemoryCache _cache;

        public SearchController(AppDbContext context, WatchPartyStore watchStore, IMemoryCache cache)
        {
            _context = context;
            _watchStore = watchStore;
            _cache = cache;
        }

        [HttpGet]
        public async Task<IActionResult> Search([FromQuery] string? q = null)
        {
            string query = (q ?? string.Empty).Trim();
            string qLower = query.ToLowerInvariant();
            var publicRoomsRaw = _watchStore.ListPublicRooms().ToList();

            string cacheKey = $"hub_search:{qLower}";
            if (query.Length == 0 && _cache.TryGetValue(cacheKey, out object? cachedOverview) && cachedOverview != null)
            {
                return Ok(new { overview = true, rooms = publicRoomsRaw.Take(5), data = cachedOverview });
            }

            var mediaList = await _context.MediaItems.AsNoTracking()
                .OrderByDescending(m => m.IsFeatured).ThenByDescending(m => m.Id)
                .ToListAsync();

            if (!string.IsNullOrEmpty(qLower))
            {
                mediaList = mediaList.Where(m =>
                    m.Title.ToLowerInvariant().Contains(qLower) ||
                    m.OriginalTitle.ToLowerInvariant().Contains(qLower) ||
                    m.Genre.ToLowerInvariant().Contains(qLower) ||
                    m.MediaType.ToLowerInvariant().Contains(qLower)).ToList();
            }

            var movies = mediaList.Take(6).Select(m => new
            {
                id = m.Id,
                title = m.Title,
                subtitle = $"{m.MediaType} • {m.ReleaseYear} • ★ {m.Rating:0.0}",
                imageUrl = m.PosterUrl,
                url = $"cinema.html?open={m.Id}"
            }).ToList();

            var modsList = await _context.GameMods.AsNoTracking()
                .Where(m => m.IsApproved)
                .OrderByDescending(m => m.IsOfficial).ThenByDescending(m => m.DownloadsCount)
                .ToListAsync();

            if (!string.IsNullOrEmpty(qLower))
            {
                modsList = modsList.Where(m =>
                    m.Title.ToLowerInvariant().Contains(qLower) ||
                    m.GameName.ToLowerInvariant().Contains(qLower) ||
                    m.Category.ToLowerInvariant().Contains(qLower)).ToList();
            }

            var mods = modsList.Take(6).Select(m => new
            {
                id = m.Id,
                title = m.Title,
                subtitle = $"{m.GameName} • v{m.ModVersion}",
                imageUrl = m.CoverUrl,
                url = $"mods.html?q={Uri.EscapeDataString(m.Title)}"
            }).ToList();

            var rooms = publicRoomsRaw;
            if (!string.IsNullOrEmpty(qLower))
            {
                rooms = rooms.Where(r => (r.ToString() ?? "").Contains(qLower, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            var payload = new { query, movies, mods, rooms = rooms.Take(5).ToList() };
            if (query.Length == 0)
                _cache.Set(cacheKey, new { movies, mods }, TimeSpan.FromSeconds(30));

            return Ok(payload);
        }
    }
}
