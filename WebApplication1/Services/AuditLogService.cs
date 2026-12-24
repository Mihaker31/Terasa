using WebApplication1.Data;
using WebApplication1.Models;

namespace WebApplication1.Services
{
    public class AuditLogService
    {
        public static string ResolveIp(HttpRequest request) =>
            request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',').FirstOrDefault()?.Trim()
            ?? request.HttpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";

        public async Task RecordAsync(
            AppDbContext db,
            string ipAddress,
            User? actor,
            string action,
            string target,
            string details = "")
        {
            try
            {
                db.AuditLogs.Add(new AuditLog
                {
                    ActorUserId = actor?.Id ?? 0,
                    ActorName = actor?.Username ?? "Система",
                    Action = action.Length > 80 ? action[..80] : action,
                    Target = target.Length > 140 ? target[..140] : target,
                    Details = details.Length > 400 ? details[..400] : details,
                    IpAddress = string.IsNullOrWhiteSpace(ipAddress) ? "unknown" : ipAddress,
                    CreatedAt = DateTime.Now
                });
                await db.SaveChangesAsync();
            }
            catch { }
        }

        public async Task RecordAsync(
            AppDbContext db,
            HttpRequest request,
            User? actor,
            string action,
            string target,
            string details = "")
        {
            await RecordAsync(db, ResolveIp(request), actor, action, target, details);
        }
    }
}
