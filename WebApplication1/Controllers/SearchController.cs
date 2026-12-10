using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using WebApplication1.Data;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class SearchController : ControllerBase
    {
        private const int MaxQueryChars = 100;
        private const int MaxResultsPerCategory = 6;
        private const int MaxRoomsResult = 5;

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
        public async Task<IActionResult> Search([FromQuery] string? q = null, CancellationToken ct = default)
        {
            Response.Headers["Cache-Control"] = "no-store";

            string query = (q ?? string.Empty).Trim();
            if (query.Length > MaxQueryChars)
                query = query[..MaxQueryChars];

            string qLower = query.ToLowerInvariant();
            var publicRooms = _watchStore.ListPublicRooms().ToList();

            if (query.Length == 0)
            {
                const string overviewCacheKey = "hub_search:overview:v1";
                if (!_cache.TryGetValue(overviewCacheKey, out (List<object> Movies, List<object> Mods) cached) ||
                    cached.Movies == null || cached.Mods == null)
                {
                    cached = await LoadCatalogSnapshotAsync(string.Empty, ct);
                    _cache.Set(overviewCacheKey, cached, TimeSpan.FromSeconds(30));
                }

                return Ok(new
                {
                    overview = true,
                    rooms = publicRooms.Take(MaxRoomsResult).ToList(),
                    data = new
                    {
                        movies = cached.Movies,
                        mods = cached.Mods
                    }
                });
            }

            var (movies, mods) = await LoadCatalogSnapshotAsync(qLower, ct);
            var filteredRooms = FilterRooms(publicRooms, qLower).Take(MaxRoomsResult).ToList();

            return Ok(new
            {
                query,
                movies,
                mods,
                rooms = filteredRooms
            });
        }

        private async Task<(List<object> Movies, List<object> Mods)> LoadCatalogSnapshotAsync(string qLower, CancellationToken ct)
        {
            var mediaQuery = _context.MediaItems.AsNoTracking()
                .OrderByDescending(m => m.IsFeatured)
                .ThenByDescending(m => m.Id);

            if (!string.IsNullOrEmpty(qLower))
            {
                mediaQuery = mediaQuery
                    .Where(m =>
                        m.Title.ToLower().Contains(qLower) ||
                        m.OriginalTitle.ToLower().Contains(qLower) ||
                        m.Genre.ToLower().Contains(qLower) ||
                        m.MediaType.ToLower().Contains(qLower))
                    .OrderByDescending(m => m.IsFeatured)
                    .ThenByDescending(m => m.Id);
            }

            var movies = await mediaQuery
                .Take(MaxResultsPerCategory)
                .Select(m => new
                {
                    id = m.Id,
                    title = m.Title,
                    subtitle = $"{m.MediaType} • {m.ReleaseYear} • ★ {m.Rating:0.0}",
                    imageUrl = m.PosterUrl,
                    url = $"cinema.html?open={m.Id}"
                })
                .ToListAsync(ct);

            var modsQuery = _context.GameMods.AsNoTracking()
                .Where(m => m.IsApproved);

            if (!string.IsNullOrEmpty(qLower))
            {
                modsQuery = modsQuery.Where(m =>
                    m.Title.ToLower().Contains(qLower) ||
                    m.GameName.ToLower().Contains(qLower) ||
                    m.Category.ToLower().Contains(qLower));
            }

            var mods = await modsQuery
                .OrderByDescending(m => m.IsOfficial)
                .ThenByDescending(m => m.DownloadsCount)
                .Take(MaxResultsPerCategory)
                .Select(m => new
                {
                    id = m.Id,
                    title = m.Title,
                    subtitle = $"{m.GameName} • v{m.ModVersion}",
                    imageUrl = m.CoverUrl,
                    url = $"mods.html?q={Uri.EscapeDataString(m.Title)}"
                })
                .ToListAsync(ct);

            return (movies.Cast<object>().ToList(), mods.Cast<object>().ToList());
        }

        private static List<object> FilterRooms(IEnumerable<object> rooms, string qLower)
        {
            var matched = new List<object>();
            foreach (var room in rooms)
            {
                if (room == null) continue;
                try
                {
                    string json = JsonSerializer.Serialize(room);
                    if (json.Contains(qLower, StringComparison.OrdinalIgnoreCase))
                        matched.Add(room);
                }
                catch { }
            }
            return matched;
        }
    }
}
