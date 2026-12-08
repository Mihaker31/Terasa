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
        private readonly AppDbContext _context;
        private readonly AccessControlService _access;
        public TasksController(AppDbContext context, AccessControlService access) { _context = context; _access = access; }

        [HttpGet]
        public async Task<IActionResult> GetAll() =>
            Ok(await _context.ProjectTasks.AsNoTracking().OrderBy(t => t.Stage).ThenBy(t => t.Id).ToListAsync());

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] ProjectTask task)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (task == null || string.IsNullOrWhiteSpace(task.Title)) return BadRequest(new { message = "Вкажіть назву" });
            task.Id = 0; task.Title = task.Title.Trim(); task.CreatedAt = DateTime.Now;
            _context.ProjectTasks.Add(task);
            await _context.SaveChangesAsync();
            return Ok(task);
        }

        [HttpPut("{id}/toggle")]
        public async Task<IActionResult> Toggle(int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var t = await _context.ProjectTasks.FindAsync(id);
            if (t == null) return NotFound();
            t.IsCompleted = !t.IsCompleted;
            await _context.SaveChangesAsync();
            return Ok(t);
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var t = await _context.ProjectTasks.FindAsync(id);
            if (t == null) return NotFound();
            _context.ProjectTasks.Remove(t);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Видалено" });
        }
    }
}
