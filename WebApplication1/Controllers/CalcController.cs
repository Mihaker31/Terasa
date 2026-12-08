using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using WebApplication1.Data;
using WebApplication1.Models;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class CalcController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly AccessControlService _access;

        public CalcController(AppDbContext context, AccessControlService access)
        {
            _context = context;
            _access = access;
        }

        [HttpGet("calculate")]
        public async Task<IActionResult> Calculate(double a, double b, string op, int userId)
        {
            if (double.IsNaN(a) || double.IsInfinity(a) || double.IsNaN(b) || double.IsInfinity(b))
                return BadRequest(new { error = "Некоректне число" });

            double result; string eq;
            string aStr = a.ToString("G10", CultureInfo.InvariantCulture);
            string bStr = b.ToString("G10", CultureInfo.InvariantCulture);

            switch (op)
            {
                case "add": result = a + b; eq = $"{aStr} + {bStr}"; break;
                case "sub": result = a - b; eq = $"{aStr} − {bStr}"; break;
                case "mul": result = a * b; eq = $"{aStr} × {bStr}"; break;
                case "div": if (b == 0) return BadRequest(new { error = "Ділення на нуль" }); result = a / b; eq = $"{aStr} ÷ {bStr}"; break;
                case "pow": result = Math.Pow(a, b); eq = $"{aStr} ^ {bStr}"; break;
                case "sqrt": if (a < 0) return BadRequest(new { error = "Корінь із від'ємного" }); result = Math.Sqrt(a); eq = $"√{aStr}"; break;
                case "percent": result = (a * b) / 100.0; eq = $"{bStr}% від {aStr}"; break;
                case "mod": if (b == 0) return BadRequest(new { error = "Ділення на нуль" }); result = a % b; eq = $"{aStr} mod {bStr}"; break;
                case "sin": result = Math.Sin(a * Math.PI / 180.0); eq = $"sin({aStr}°)"; break;
                case "cos": result = Math.Cos(a * Math.PI / 180.0); eq = $"cos({aStr}°)"; break;
                case "log": if (a <= 0) return BadRequest(new { error = "Число > 0" }); result = Math.Log10(a); eq = $"log₁₀({aStr})"; break;
                default: return BadRequest(new { error = "Невідома операція" });
            }

            if (double.IsNaN(result) || double.IsInfinity(result)) return BadRequest(new { error = "Переповнення" });
            result = Math.Round(result, 8);
            string full = $"{eq} = {result.ToString("G12", CultureInfo.InvariantCulture)}";

            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            int targetUserId = caller != null && decision != null && !decision.IsBanned ? caller.Id : 0;
            if (targetUserId > 0)
            {
                _context.CalculationHistories.Add(new CalculationHistory { UserId = targetUserId, Equation = full, CreatedAt = DateTime.Now });
                await _context.SaveChangesAsync();
            }
            return Ok(new { answer = result, equation = full });
        }

        [HttpGet("history/{userId}")]
        public async Task<IActionResult> GetHistory(int userId)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);
            if (caller.Id != userId && !decision.CanAccessAdmin) return StatusCode(403);

            return Ok(await _context.CalculationHistories.AsNoTracking()
                .Where(h => h.UserId == userId)
                .OrderByDescending(h => h.CreatedAt)
                .Take(25)
                .Select(h => new { h.Id, h.Equation, h.CreatedAt })
                .ToListAsync());
        }

        [HttpDelete("history/{userId}")]
        public async Task<IActionResult> ClearHistory(int userId)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);
            if (caller.Id != userId && !decision.CanAccessAdmin) return StatusCode(403);

            var r = await _context.CalculationHistories.Where(h => h.UserId == userId).ToListAsync();
            if (r.Any()) { _context.CalculationHistories.RemoveRange(r); await _context.SaveChangesAsync(); }
            return Ok(new { message = "Очищено" });
        }

        [HttpDelete("history/item/{id}")]
        public async Task<IActionResult> DeleteHistoryItem(int id)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);

            var r = await _context.CalculationHistories.FindAsync(id);
            if (r == null) return NotFound();
            if (r.UserId != caller.Id && !decision.CanAccessAdmin) return StatusCode(403);

            _context.CalculationHistories.Remove(r);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Видалено" });
        }
    }
}
