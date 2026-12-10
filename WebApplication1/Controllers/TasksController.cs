using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebApplication1.Data;
using WebApplication1.Models;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class TasksController : ControllerBase
    {
        private const int MaxTitleChars = 200;
        private const int MaxStageChars = 100;

        private static readonly HashSet<string> AllowedPriorities = new(StringComparer.Ordinal)
        {
            "Важливо",
            "Середній",
            "Згодом"
        };

        private readonly AppDbContext _context;
        private readonly AccessControlService _access;

        public TasksController(AppDbContext context, AccessControlService access)
        {
            _context = context;
            _access = access;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var list = await _context.ProjectTasks
                .AsNoTracking()
                .OrderBy(t => t.Stage)
                .ThenBy(t => t.Id)
                .ToListAsync(ct);

            return Ok(list);
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] ProjectTask? task, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            if (task == null || string.IsNullOrWhiteSpace(task.Title))
                return BadRequest(new { message = "Вкажіть назву" });

            string title = ClampText(task.Title, MaxTitleChars);
            string stage = ClampText(task.Stage, MaxStageChars, "Платформа, UX та безпека");
            string rawPriority = (task.Priority ?? string.Empty).Trim();
            string priority = AllowedPriorities.Contains(rawPriority) ? rawPriority : "Середній";

            var entity = new ProjectTask
            {
                Title = title,
                Stage = stage,
                Priority = priority,
                IsCompleted = false,
                CreatedAt = DateTime.UtcNow
            };

            _context.ProjectTasks.Add(entity);
            await _context.SaveChangesAsync(ct);
            return Ok(entity);
        }

        [HttpPut("{id}/toggle")]
        public async Task<IActionResult> Toggle(int id, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });
            if (id <= 0) return NotFound();

            var t = await _context.ProjectTasks.FindAsync(new object[] { id }, ct);
            if (t == null) return NotFound();

            t.IsCompleted = !t.IsCompleted;
            await _context.SaveChangesAsync(ct);
            return Ok(t);
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });
            if (id <= 0) return NotFound();

            var t = await _context.ProjectTasks.FindAsync(new object[] { id }, ct);
            if (t == null) return NotFound();

            _context.ProjectTasks.Remove(t);
            await _context.SaveChangesAsync(ct);
            return Ok(new { message = "Видалено" });
        }

        private static string ClampText(string? raw, int maxLen, string fallback = "")
        {
            string clean = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return fallback;
            return clean.Length > maxLen ? clean[..maxLen] : clean;
        }
    }
}
