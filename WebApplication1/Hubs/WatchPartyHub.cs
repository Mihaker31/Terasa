using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using WebApplication1.Data;
using WebApplication1.Models;
using WebApplication1.Models.Cinema;
using WebApplication1.Services;

namespace WebApplication1.Hubs
{
    public class WatchPartyHub : Hub
    {
        private readonly WatchPartyStore _store;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly BadgeService _badges;
        private readonly AccessControlService _access;
        private readonly AuditLogService _audit;
        private readonly TelegramNotifyService _telegram;

        // Per-connection lightweight rate limiting ("connId:action" -> last allowed UTC ticks)
        private static readonly ConcurrentDictionary<string, long> _rateLimits = new();

        private static readonly HashSet<string> AllowedVoiceSignals = new(StringComparer.OrdinalIgnoreCase)
        {
            "offer", "answer", "ice"
        };

        private static readonly string[] CursorPalette =
        {
            "#f43f5e", "#38bdf8", "#22c55e", "#f59e0b", "#a855f7", "#ec4899", "#14b8a6", "#fb7185"
        };

        private static readonly Regex SafeHexColorRegex =
            new(@"^#[0-9a-fA-F]{6}$", RegexOptions.Compiled);

        private const int MaxVoicePayloadChars = 32_768;
        private const int MaxScreenPayloadChars = 48_000;
        private static readonly HashSet<string> AllowedScreenQualities = new(StringComparer.OrdinalIgnoreCase)
        {
            "720p30", "1080p30", "1080p60"
        };
        private const int MaxVideoUrlChars = 2_048;
        private const int MaxTitleChars = 180;
        private const int MaxUsernameChars = 28;
        private const int MaxChatChars = 400;

        public WatchPartyHub(
            WatchPartyStore store,
            IServiceScopeFactory scopeFactory,
            BadgeService badges,
            AccessControlService access,
            AuditLogService audit,
            TelegramNotifyService telegram)
        {
            _store = store;
            _scopeFactory = scopeFactory;
            _badges = badges;
            _access = access;
            _audit = audit;
            _telegram = telegram;
        }

        #region Internal Helpers (Identity, Validation, Rate Limiting, Lifecycle)

        private bool AllowRate(string action, int minIntervalMs)
        {
            string key = $"{Context.ConnectionId}:{action}";
            long now = DateTime.UtcNow.Ticks;
            long minDelta = TimeSpan.FromMilliseconds(minIntervalMs).Ticks;

            while (true)
            {
                if (_rateLimits.TryGetValue(key, out long prev))
                {
                    if (now - prev < minDelta) return false;
                    if (_rateLimits.TryUpdate(key, now, prev)) return true;
                }
                else
                {
                    if (_rateLimits.TryAdd(key, now)) return true;
                }
            }
        }

        private static void ClearConnectionRateLimits(string connectionId)
        {
            string prefix = connectionId + ":";
            foreach (var key in _rateLimits.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    _rateLimits.TryRemove(key, out _);
            }
        }

        private static string NormalizeVideoTitle(string? raw, string fallback)
        {
            string clean = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return fallback;
            return clean.Length > MaxTitleChars ? clean[..MaxTitleChars] : clean;
        }

        private static string? NormalizeSafeVideoUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return null;
            string clean = rawUrl.Trim();
            if (clean.Length > MaxVideoUrlChars) return null;

            if (clean.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) && !clean.Contains(".."))
                return clean;

            if (Uri.TryCreate(clean, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
            {
                return clean;
            }

            return null;
        }

        private static string NormalizeSourceType(string? sourceType, string videoUrl)
        {
            if (videoUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                videoUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                return "youtube";
            }

            string clean = (sourceType ?? string.Empty).Trim().ToLowerInvariant();
            return clean is "youtube" or "catalog" or "direct" or "hls" ? clean : "direct";
        }

        private static string PickCursorColor(int userId, string connId)
        {
            int seed = userId != 0 ? Math.Abs(userId) : (connId?.GetHashCode() ?? 0);
            return CursorPalette[Math.Abs(seed) % CursorPalette.Length];
        }

        private void TrackActivityInBackground(
            int userId,
            int watchRooms = 0,
            int voiceJoins = 0,
            int rouletteSwipes = 0,
            int momentsSaved = 0,
            int ratingsSubmitted = 0)
        {
            if (userId <= 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await _badges.IncrementActivityAsync(db, userId, watchRooms, voiceJoins, rouletteSwipes, momentsSaved, ratingsSubmitted);
                }
                catch { }
            });
        }

        private static string ComputeIpHash(HttpRequest? request)
        {
            if (request == null) return string.Empty;
            string ip = AuditLogService.ResolveIp(request);
            if (string.IsNullOrWhiteSpace(ip) || ip == "unknown") return string.Empty;
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(ip));
            return Convert.ToHexString(bytes);
        }

        private static bool IsHostOrAdmin(WatchRoom room, WatchParticipant? participant)
        {
            if (participant == null) return false;
            return participant.IsHost || participant.IsAdmin;
        }

        private async Task<(int UserId, string Username, string Badge, bool IsAuthenticated, bool IsBanned, bool IsAdmin)> ResolveCallerIdentityAsync(
            int claimedUserId,
            string? claimedUsername)
        {
            var httpReq = Context.GetHttpContext()?.Request;
            if (httpReq != null)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var (authUser, decision) = await _access.ResolveCallerAsync(db, httpReq);
                    if (authUser != null && decision != null)
                    {
                        if (decision.IsBanned)
                            return (authUser.Id, authUser.Username, string.Empty, true, true, false);

                        bool isAdmin = decision.CanAccessAdmin;
                        string badge = string.Empty;
                        try
                        {
                            var (_, top, _) = await _badges.ComputeUserBadgesAsync(db, authUser, decision);
                            if (top != null) badge = $"{top.Icon} {top.Title}";
                        }
                        catch { }

                        string authName = string.IsNullOrWhiteSpace(authUser.Username) ? $"Користувач #{authUser.Id}" : authUser.Username.Trim();
                        if (authName.Length > MaxUsernameChars) authName = authName[..MaxUsernameChars];
                        return (authUser.Id, authName, badge, true, false, isAdmin);
                    }
                }
                catch { }
            }

            // Guest caller: never permit positive IDs (prevents impersonating registered users)
            int guestId = claimedUserId < 0 ? claimedUserId : -Random.Shared.Next(100_000, 999_999);
            string guestName = string.IsNullOrWhiteSpace(claimedUsername)
                ? $"Гість #{Math.Abs(guestId % 1000)}"
                : claimedUsername.Trim();
            if (guestName.Length > MaxUsernameChars) guestName = guestName[..MaxUsernameChars];

            return (guestId, guestName, string.Empty, false, false, false);
        }

        private async Task LeaveCurrentRoomAsync(string connectionId, string? skipIfRoomCode = null)
        {
            if (!_store.TryPopConnection(connectionId, out string prevCode)) return;

            if (!string.IsNullOrEmpty(skipIfRoomCode) &&
                string.Equals(prevCode, skipIfRoomCode, StringComparison.OrdinalIgnoreCase))
            {
                _store.MapConnection(connectionId, prevCode);
                return;
            }

            var prevRoom = _store.GetRoom(prevCode);
            await Groups.RemoveFromGroupAsync(connectionId, prevCode);
            if (prevRoom == null) return;

            List<object>? participantsDto = null;
            WatchChatMessage? leaveMsg = null;
            WatchChatMessage? hostMsg = null;
            bool wasInVoice = false;
            bool wasScreenStreamer = false;
            string? activeStreamerToNotify = null;
            int newHostUserId = 0;

            lock (prevRoom.SyncLock)
            {
                var leaving = prevRoom.Participants.FirstOrDefault(p => p.ConnectionId == connectionId);
                if (leaving != null)
                {
                    wasInVoice = leaving.InVoice;
                    if (string.Equals(prevRoom.ScreenStreamerConnectionId, connectionId, StringComparison.Ordinal))
                    {
                        wasScreenStreamer = true;
                        prevRoom.ClearScreenShare();
                    }
                    else if (!string.IsNullOrEmpty(prevRoom.ScreenStreamerConnectionId))
                    {
                        activeStreamerToNotify = prevRoom.ScreenStreamerConnectionId;
                    }

                    prevRoom.Participants.Remove(leaving);
                    prevRoom.LastActivityUtc = DateTime.UtcNow;
                    prevRoom.AddChat("Система", $"{leaving.Username} вийшов із кімнати", isSystem: true);
                    leaveMsg = prevRoom.Chat[^1];

                    if (leaving.IsHost && prevRoom.Participants.Count > 0)
                    {
                        var nextHost = prevRoom.Participants[0];
                        nextHost.IsHost = true;
                        prevRoom.HostUserId = nextHost.UserId;
                        prevRoom.HostName = nextHost.Username;
                        newHostUserId = nextHost.UserId;
                        prevRoom.AddChat("Система", $"Новий хост кімнати: {nextHost.Username}", isSystem: true);
                        hostMsg = prevRoom.Chat[^1];
                    }

                    participantsDto = prevRoom.ParticipantsDto();
                }
            }

            await Clients.Group(prevRoom.Code).SendAsync("CursorLeft", connectionId);
            if (wasInVoice) await Clients.Group(prevRoom.Code).SendAsync("VoiceUserLeft", connectionId);
            if (wasScreenStreamer)
            {
                await Clients.Group(prevRoom.Code).SendAsync("ScreenShareStopped", new
                {
                    reason = "Трансляцію завершено (стрімер вийшов із кімнати)."
                });
            }
            else if (!string.IsNullOrEmpty(activeStreamerToNotify))
            {
                await Clients.Client(activeStreamerToNotify).SendAsync("ScreenViewerLeft", connectionId);
            }
            if (participantsDto != null) await Clients.Group(prevRoom.Code).SendAsync("ParticipantsUpdated", participantsDto);
            if (leaveMsg != null) await Clients.Group(prevRoom.Code).SendAsync("ChatMessage", leaveMsg);
            if (hostMsg != null)
            {
                await Clients.Group(prevRoom.Code).SendAsync("HostChanged", newHostUserId);
                await Clients.Group(prevRoom.Code).SendAsync("ChatMessage", hostMsg);
            }
        }

        #endregion

        #region Room Lifecycle & Moderation

        public async Task JoinRoom(string roomCode, int userId, string username, string? password)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null)
            {
                await Clients.Caller.SendAsync("RoomError", "Кімнату не знайдено або вона вже закрита.");
                return;
            }

            // Cleanly leave any previous room this connection was attached to (prevents ghost participants)
            await LeaveCurrentRoomAsync(Context.ConnectionId, skipIfRoomCode: room.Code);

            var (resolvedUserId, cleanName, topBadge, isAuthenticated, isBanned, isAdmin) =
                await ResolveCallerIdentityAsync(userId, username);

            if (isBanned)
            {
                await Clients.Caller.SendAsync("RoomError", "Доступ до кімнат обмежено адміністратором.");
                return;
            }

            var httpReq = Context.GetHttpContext()?.Request;
            string ipHash = ComputeIpHash(httpReq);

            bool isRoomBanned = false;
            lock (room.SyncLock)
            {
                isRoomBanned = room.IsBanned(resolvedUserId, Context.ConnectionId, ipHash);
            }

            if (isRoomBanned)
            {
                await Clients.Caller.SendAsync("RoomError", "Вас заблоковано в цій кімнаті хостом.");
                return;
            }

            object stateDto;
            List<object> participantsDto;
            WatchChatMessage joinMsg;
            bool badPass = false;

            lock (room.SyncLock)
            {
                bool alreadyInRoom = room.Participants.Any(p => p.ConnectionId == Context.ConnectionId);
                bool canBypassPassword =
                    alreadyInRoom ||
                    (room.Participants.Count == 0 && room.HostUserId == resolvedUserId) ||
                    (isAuthenticated && room.HostUserId == resolvedUserId);

                if (!string.IsNullOrEmpty(room.Password) &&
                    !canBypassPassword &&
                    !string.Equals(room.Password, (password ?? string.Empty).Trim(), StringComparison.Ordinal))
                {
                    badPass = true;
                    stateDto = new { };
                    participantsDto = new();
                    joinMsg = new();
                }
                else
                {
                    room.Participants.RemoveAll(p => p.ConnectionId == Context.ConnectionId);

                    bool isHost = room.Participants.Count == 0 ||
                                  (isAuthenticated && room.HostUserId == resolvedUserId);

                    if (room.Participants.Count == 0)
                    {
                        room.HostUserId = resolvedUserId;
                        room.HostName = cleanName;
                        isHost = true;
                    }

                    room.Participants.Add(new WatchParticipant
                    {
                        ConnectionId = Context.ConnectionId,
                        UserId = resolvedUserId,
                        Username = cleanName,
                        Badge = topBadge,
                        IsHost = isHost,
                        IsAdmin = isAdmin,
                        IpHash = ipHash
                    });
                    room.LastActivityUtc = DateTime.UtcNow;

                    room.AddChat("Система", $"{cleanName} приєднався до перегляду", isSystem: true, senderBadge: topBadge);
                    joinMsg = room.Chat[^1];
                    stateDto = room.ToStateDto();
                    participantsDto = room.ParticipantsDto();
                }
            }

            if (badPass)
            {
                await Clients.Caller.SendAsync("RoomError", "Невірний пароль кімнати.");
                return;
            }

            _store.MapConnection(Context.ConnectionId, room.Code);
            await Groups.AddToGroupAsync(Context.ConnectionId, room.Code);

            await Clients.Caller.SendAsync("RoomState", stateDto);
            await Clients.OthersInGroup(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
            await Clients.OthersInGroup(room.Code).SendAsync("ChatMessage", joinMsg);
            TrackActivityInBackground(resolvedUserId, watchRooms: 1);
        }

        public async Task ToggleControlMode(string roomCode, bool allowEveryone)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            WatchChatMessage? sysMsg = null;
            bool denied = false;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || !IsHostOrAdmin(room, p))
                {
                    denied = true;
                }
                else
                {
                    room.AllowEveryoneControl = allowEveryone;
                    room.LastActivityUtc = DateTime.UtcNow;
                    string role = p.IsHost ? "Хост" : "Адміністратор";
                    room.AddChat("Система", allowEveryone
                        ? $"{role} дозволив усім учасникам керувати плеєром і чергою."
                        : $"{role} закріпив керування плеєром і чергою лише за хостом.", isSystem: true);
                    sysMsg = room.Chat[^1];
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Змінювати режим керування може лише хост кімнати або адміністратор сайту.");
                return;
            }

            await Clients.Group(room.Code).SendAsync("ControlModeChanged", allowEveryone);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task TransferHost(string roomCode, string targetConnectionId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(targetConnectionId)) return;

            int newHostUserId = 0;
            List<object>? participantsDto = null;
            WatchChatMessage? sysMsg = null;
            bool denied = false;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (actor == null || !IsHostOrAdmin(room, actor))
                {
                    denied = true;
                }
                else if (target != null && actor.ConnectionId != target.ConnectionId)
                {
                    actor.IsHost = false;
                    target.IsHost = true;
                    room.HostUserId = target.UserId;
                    room.HostName = target.Username;
                    newHostUserId = target.UserId;
                    room.LastActivityUtc = DateTime.UtcNow;
                    string role = actor.IsHost ? "Хост" : "Адміністратор";
                    room.AddChat("Система", $"{role} {actor.Username} передав права хоста користувачу {target.Username}", isSystem: true);
                    sysMsg = room.Chat[^1];
                    participantsDto = room.ParticipantsDto();
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Передавати права хоста може лише поточний хост або адміністратор.");
                return;
            }

            if (participantsDto != null)
            {
                await Clients.Group(room.Code).SendAsync("HostChanged", newHostUserId);
                await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
                if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
        }

        public async Task MuteParticipant(string roomCode, string targetConnectionId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(targetConnectionId)) return;

            bool muted = false;
            List<object>? participantsDto = null;
            WatchChatMessage? sysMsg = null;
            bool denied = false;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (actor == null || !IsHostOrAdmin(room, actor))
                {
                    denied = true;
                }
                else if (target != null && target.InVoice)
                {
                    target.IsMuted = true;
                    room.LastActivityUtc = DateTime.UtcNow;
                    string role = actor.IsHost ? "Хост" : "Адміністратор";
                    room.AddChat("Система", $"{role} вимкнув мікрофон учаснику {target.Username}", isSystem: true);
                    sysMsg = room.Chat[^1];
                    participantsDto = room.ParticipantsDto();
                    muted = true;
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Вимкнути мікрофон учаснику може лише хост або адміністратор.");
                return;
            }

            if (muted)
            {
                await Clients.Client(targetConnectionId).SendAsync("ForceMutedByHost", "Хост вимкнув ваш мікрофон.");
                if (participantsDto != null) await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
                if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
        }

        public async Task DeleteChatMessage(string roomCode, string messageId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(messageId)) return;

            bool deleted = false;
            bool denied = false;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (actor == null || !IsHostOrAdmin(room, actor))
                {
                    denied = true;
                }
                else
                {
                    deleted = room.DeleteChatMessage(messageId);
                    if (deleted)
                    {
                        room.LastActivityUtc = DateTime.UtcNow;
                    }
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Видаляти повідомлення може лише хост або адміністратор.");
                return;
            }

            if (deleted)
            {
                await Clients.Group(room.Code).SendAsync("ChatMessageDeleted", messageId.Trim());
            }
        }

        public async Task KickParticipant(string roomCode, string targetConnectionId, bool ban = true)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(targetConnectionId)) return;

            bool kicked = false;
            bool wasInVoice = false;
            bool wasScreenStreamer = false;
            string? activeStreamerToNotify = null;
            bool denied = false;
            List<object>? participantsDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (actor == null || !IsHostOrAdmin(room, actor))
                {
                    denied = true;
                }
                else if (target != null && actor.ConnectionId != target.ConnectionId)
                {
                    wasInVoice = target.InVoice;
                    if (string.Equals(room.ScreenStreamerConnectionId, targetConnectionId, StringComparison.Ordinal))
                    {
                        wasScreenStreamer = true;
                        room.ClearScreenShare();
                    }
                    else if (!string.IsNullOrEmpty(room.ScreenStreamerConnectionId))
                    {
                        activeStreamerToNotify = room.ScreenStreamerConnectionId;
                    }

                    if (ban)
                    {
                        room.BanParticipant(target);
                    }
                    room.Participants.Remove(target);
                    room.LastActivityUtc = DateTime.UtcNow;
                    string role = actor.IsHost ? "Хост" : "Адміністратор";
                    string actionText = ban
                        ? $"{role} виключив та заблокував {target.Username} у цій кімнаті"
                        : $"{role} виключив {target.Username} із кімнати";
                    room.AddChat("Система", actionText, isSystem: true);
                    sysMsg = room.Chat[^1];
                    participantsDto = room.ParticipantsDto();
                    kicked = true;
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Виключати учасників може лише хост або адміністратор.");
                return;
            }

            if (kicked)
            {
                _store.TryPopConnection(targetConnectionId, out _);
                ClearConnectionRateLimits(targetConnectionId);
                await Groups.RemoveFromGroupAsync(targetConnectionId, room.Code);
                await Clients.Client(targetConnectionId).SendAsync("KickedFromRoom", ban
                    ? "Хост виключив та заблокував вас у цій кімнаті."
                    : "Хост виключив вас із кімнати.");
                await Clients.Group(room.Code).SendAsync("CursorLeft", targetConnectionId);
                if (wasInVoice) await Clients.Group(room.Code).SendAsync("VoiceUserLeft", targetConnectionId);
                if (wasScreenStreamer)
                {
                    await Clients.Group(room.Code).SendAsync("ScreenShareStopped", new
                    {
                        reason = "Трансляцію завершено."
                    });
                }
                else if (!string.IsNullOrEmpty(activeStreamerToNotify))
                {
                    await Clients.Client(activeStreamerToNotify).SendAsync("ScreenViewerLeft", targetConnectionId);
                }
                if (participantsDto != null) await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
                if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
        }

        public async Task EndRoom(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            bool canClose = false;
            string closerRole = "Хост";

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p != null && IsHostOrAdmin(room, p))
                {
                    canClose = true;
                    closerRole = p.IsHost ? "Хост" : "Адміністратор";
                }
            }

            if (!canClose)
            {
                await Clients.Caller.SendAsync("RoomToast", "Закрити кімнату може лише хост або адміністратор сайту.");
                return;
            }

            _store.TryRemoveRoom(room.Code);
            await Clients.Group(room.Code).SendAsync("RoomEnded", $"{closerRole} завершив роботу кімнати.");
        }

        public async Task ReportItem(string roomCode, string reportType, string targetId, string targetName, string reason)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(reason)) return;

            if (!AllowRate("report", 4000))
            {
                await Clients.Caller.SendAsync("RoomToast", "Зачекайте кілька секунд перед наступною скаргою.");
                return;
            }

            string cleanType = (reportType ?? string.Empty).Trim().ToLowerInvariant();
            if (cleanType is not ("message" or "participant")) cleanType = "participant";

            string cleanReason = reason.Trim();
            if (cleanReason.Length > 160) cleanReason = cleanReason[..160];

            string cleanTargetName = (targetName ?? string.Empty).Trim();
            if (cleanTargetName.Length > 60) cleanTargetName = cleanTargetName[..60];
            if (string.IsNullOrEmpty(cleanTargetName)) cleanTargetName = "Невідомо";

            string cleanTargetId = (targetId ?? string.Empty).Trim();
            if (cleanTargetId.Length > 64) cleanTargetId = cleanTargetId[..64];

            string reporterName = "Гість";
            int reporterUserId = 0;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p != null)
                {
                    reporterName = p.Username;
                    reporterUserId = p.UserId;
                }
            }

            var httpReq = Context.GetHttpContext()?.Request;
            string ip = httpReq != null ? AuditLogService.ResolveIp(httpReq) : "unknown";

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                User? reporterUser = null;
                if (reporterUserId > 0)
                {
                    reporterUser = await db.Users.FindAsync(reporterUserId);
                }

                string auditAction = cleanType == "message" ? "WatchParty.ReportMessage" : "WatchParty.ReportParticipant";
                string auditTarget = $"Кімната {room.Code}: {cleanTargetName} ({cleanTargetId})";
                string auditDetails = $"Причина: {cleanReason}. Скаржник: {reporterName} (ID {reporterUserId})";

                await _audit.RecordAsync(db, ip, reporterUser, auditAction, auditTarget, auditDetails);
            }
            catch { }

            string typeLabel = cleanType == "message" ? "повідомлення в чаті" : "учасника";
            string tgMsg =
                $"🚩 <b>Скарга на {typeLabel} (Watch Together)</b>\n" +
                $"Кімната: <code>{System.Net.WebUtility.HtmlEncode(room.Code)}</code> («{System.Net.WebUtility.HtmlEncode(room.Name)}»)\n" +
                $"Ціль: <b>{System.Net.WebUtility.HtmlEncode(cleanTargetName)}</b>\n" +
                $"Причина: <b>{System.Net.WebUtility.HtmlEncode(cleanReason)}</b>\n" +
                $"Скаржник: {System.Net.WebUtility.HtmlEncode(reporterName)} (ID {reporterUserId}, {ip})";
            _telegram.SendInBackground(tgMsg);

            await Clients.Caller.SendAsync("RoomToast", "Дякуємо! Скаргу надіслано адміністраторам сайту.");
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            ClearConnectionRateLimits(Context.ConnectionId);
            await LeaveCurrentRoomAsync(Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }

        #endregion

        #region Real-Time WebRTC Voice Chat

        public async Task JoinVoice(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            List<object> existingVoicePeers;
            List<object> participantsDto;
            WatchChatMessage? sysMsg = null;
            string callerName = string.Empty;
            int callerUserId = 0;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;

                existingVoicePeers = room.Participants
                    .Where(x => x.InVoice && x.ConnectionId != Context.ConnectionId)
                    .Select(x => (object)new { x.ConnectionId, x.Username, x.IsMuted })
                    .ToList();

                bool newlyJoined = !p.InVoice;
                p.InVoice = true;
                p.IsMuted = false;
                callerName = p.Username;
                callerUserId = p.UserId;
                room.LastActivityUtc = DateTime.UtcNow;

                if (newlyJoined)
                {
                    room.AddChat("Система", $"{p.Username} приєднався до голосового чату", isSystem: true);
                    sysMsg = room.Chat[^1];
                }

                participantsDto = room.ParticipantsDto();
            }

            TrackActivityInBackground(callerUserId, voiceJoins: 1);
            await Clients.Caller.SendAsync("VoicePeersList", existingVoicePeers);
            await Clients.OthersInGroup(room.Code).SendAsync("VoiceUserJoined", new { connectionId = Context.ConnectionId, username = callerName });
            await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task LeaveVoice(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            List<object>? participantsDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || !p.InVoice) return;

                p.InVoice = false;
                p.IsMuted = false;
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", $"{p.Username} вийшов із голосового чату", isSystem: true);
                sysMsg = room.Chat[^1];
                participantsDto = room.ParticipantsDto();
            }

            await Clients.OthersInGroup(room.Code).SendAsync("VoiceUserLeft", Context.ConnectionId);
            if (participantsDto != null) await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task SetVoiceMute(string roomCode, bool isMuted)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            List<object>? participantsDto = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || !p.InVoice) return;
                p.IsMuted = isMuted;
                room.LastActivityUtc = DateTime.UtcNow;
                participantsDto = room.ParticipantsDto();
            }

            if (participantsDto != null)
                await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
        }

        public async Task SendVoiceSignal(string roomCode, string targetConnectionId, string signalType, string payload)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null ||
                string.IsNullOrWhiteSpace(targetConnectionId) ||
                string.IsNullOrWhiteSpace(signalType) ||
                string.IsNullOrEmpty(payload) ||
                payload.Length > MaxVoicePayloadChars ||
                !AllowedVoiceSignals.Contains(signalType.Trim()))
            {
                return;
            }

            string senderName;
            lock (room.SyncLock)
            {
                var sender = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (sender == null || target == null || !sender.InVoice || !target.InVoice) return;
                senderName = sender.Username;
            }

            await Clients.Client(targetConnectionId).SendAsync("VoiceSignal", new
            {
                fromConnectionId = Context.ConnectionId,
                fromUsername = senderName,
                signalType = signalType.Trim().ToLowerInvariant(),
                payload
            });
        }

        #endregion

        #region Live WebRTC Screen / Tab Stream

        public async Task StartScreenShare(string roomCode, string? title, bool hasAudio, string? quality)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string cleanTitle = NormalizeVideoTitle(title, "Трансляція вкладки");
            string cleanQuality = !string.IsNullOrWhiteSpace(quality) && AllowedScreenQualities.Contains(quality.Trim())
                ? quality.Trim().ToLowerInvariant()
                : "1080p30";

            bool denied = false;
            string? denyReason = null;
            string? previousStreamerConnId = null;
            object? screenDto = null;
            List<object>? viewers = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (actor == null) return;

                bool canStart = IsHostOrAdmin(room, actor) || room.AllowEveryoneControl;
                if (!canStart)
                {
                    denied = true;
                    denyReason = "Запускати трансляцію вкладки може лише хост кімнати (або увімкніть режим «Керують усі»).";
                }
                else if (!string.IsNullOrEmpty(room.ScreenStreamerConnectionId) &&
                         !string.Equals(room.ScreenStreamerConnectionId, Context.ConnectionId, StringComparison.Ordinal) &&
                         !IsHostOrAdmin(room, actor))
                {
                    denied = true;
                    denyReason = $"Зараз уже транслює {room.ScreenStreamerName}.";
                }
                else
                {
                    if (!string.IsNullOrEmpty(room.ScreenStreamerConnectionId) &&
                        !string.Equals(room.ScreenStreamerConnectionId, Context.ConnectionId, StringComparison.Ordinal))
                    {
                        previousStreamerConnId = room.ScreenStreamerConnectionId;
                    }

                    room.ScreenStreamerConnectionId = Context.ConnectionId;
                    room.ScreenStreamerName = actor.Username;
                    room.ScreenStreamTitle = cleanTitle;
                    room.ScreenStreamHasAudio = hasAudio;
                    room.ScreenStreamQuality = cleanQuality;
                    room.ScreenStreamStartedAtUtc = DateTime.UtcNow;
                    room.IsPlaying = false;
                    room.StateUpdatedAtUtc = DateTime.UtcNow;
                    room.LastActivityUtc = DateTime.UtcNow;

                    string audioBadge = hasAudio ? "зі звуком" : "без звуку";
                    room.AddChat("Система", $"📺 {actor.Username} запустив трансляцію вкладки «{cleanTitle}» ({cleanQuality}, {audioBadge})", isSystem: true);
                    sysMsg = room.Chat[^1];
                    screenDto = room.ScreenShareDto();
                    viewers = room.Participants
                        .Where(p => p.ConnectionId != Context.ConnectionId)
                        .Select(p => (object)new { connectionId = p.ConnectionId, username = p.Username })
                        .ToList();
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", denyReason ?? "Недостатньо прав для трансляції.");
                return;
            }

            if (!string.IsNullOrEmpty(previousStreamerConnId))
            {
                await Clients.Client(previousStreamerConnId).SendAsync("ScreenShareStopped", new
                {
                    reason = "Хост перехопив трансляцію вкладки."
                });
            }

            if (screenDto != null)
            {
                await Clients.Group(room.Code).SendAsync("ScreenShareStarted", screenDto);
                await Clients.Caller.SendAsync("ScreenViewersList", viewers ?? new List<object>());
            }
            if (sysMsg != null)
                await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task StopScreenShare(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            bool stopped = false;
            bool denied = false;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (actor == null) return;
                if (string.IsNullOrEmpty(room.ScreenStreamerConnectionId)) return;

                bool isStreamer = string.Equals(room.ScreenStreamerConnectionId, Context.ConnectionId, StringComparison.Ordinal);
                if (!isStreamer && !IsHostOrAdmin(room, actor))
                {
                    denied = true;
                }
                else
                {
                    room.ClearScreenShare();
                    room.LastActivityUtc = DateTime.UtcNow;
                    room.AddChat("Система", $"📺 {actor.Username} завершив трансляцію вкладки", isSystem: true);
                    sysMsg = room.Chat[^1];
                    stopped = true;
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Зупинити трансляцію може лише стрімер або хост кімнати.");
                return;
            }

            if (stopped)
            {
                await Clients.Group(room.Code).SendAsync("ScreenShareStopped", new
                {
                    reason = "Трансляцію вкладки завершено."
                });
                if (sysMsg != null)
                    await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
        }

        public async Task RequestScreenShare(string roomCode)
        {
            if (!AllowRate("screen-req", 600)) return;
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? streamerConnId = null;
            string viewerName = string.Empty;
            object? screenDto = null;

            lock (room.SyncLock)
            {
                var viewer = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (viewer == null) return;
                if (string.IsNullOrEmpty(room.ScreenStreamerConnectionId) ||
                    string.Equals(room.ScreenStreamerConnectionId, Context.ConnectionId, StringComparison.Ordinal))
                {
                    return;
                }

                streamerConnId = room.ScreenStreamerConnectionId;
                viewerName = viewer.Username;
                screenDto = room.ScreenShareDto();
            }

            if (!string.IsNullOrEmpty(streamerConnId))
            {
                if (screenDto != null)
                    await Clients.Caller.SendAsync("ScreenShareStarted", screenDto);

                await Clients.Client(streamerConnId).SendAsync("ScreenViewerJoined", new
                {
                    connectionId = Context.ConnectionId,
                    username = viewerName
                });
            }
        }

        public async Task SendScreenSignal(string roomCode, string targetConnectionId, string signalType, string payload)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null ||
                string.IsNullOrWhiteSpace(targetConnectionId) ||
                string.IsNullOrWhiteSpace(signalType) ||
                string.IsNullOrEmpty(payload) ||
                payload.Length > MaxScreenPayloadChars ||
                !AllowedVoiceSignals.Contains(signalType.Trim()))
            {
                return;
            }

            string senderName;
            lock (room.SyncLock)
            {
                if (string.IsNullOrEmpty(room.ScreenStreamerConnectionId)) return;

                var sender = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (sender == null || target == null) return;

                // Enforce star topology: signals are only exchanged between the active streamer and viewers
                bool senderIsStreamer = string.Equals(room.ScreenStreamerConnectionId, sender.ConnectionId, StringComparison.Ordinal);
                bool targetIsStreamer = string.Equals(room.ScreenStreamerConnectionId, target.ConnectionId, StringComparison.Ordinal);
                if (!senderIsStreamer && !targetIsStreamer) return;

                senderName = sender.Username;
            }

            await Clients.Client(targetConnectionId).SendAsync("ScreenSignal", new
            {
                fromConnectionId = Context.ConnectionId,
                fromUsername = senderName,
                signalType = signalType.Trim().ToLowerInvariant(),
                payload
            });
        }

        #endregion

        #region Playback Sync & Video Queue

        public async Task SyncPlayback(string roomCode, string action, double timeSeconds, double playbackRate)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(action)) return;

            string safeAction = action.Trim().ToLowerInvariant();
            if (safeAction is not ("play" or "pause" or "seek" or "rate")) return;

            object syncPayload;
            lock (room.SyncLock)
            {
                var participant = room.Participants.FirstOrDefault(p => p.ConnectionId == Context.ConnectionId);
                if (participant == null) return;
                if (!participant.IsHost && !room.AllowEveryoneControl) return;

                double safeTime = Math.Max(0, double.IsFinite(timeSeconds) ? timeSeconds : 0);
                double safeRate = Math.Clamp(double.IsFinite(playbackRate) ? playbackRate : 1.0, 0.5, 2.0);

                room.PositionSeconds = safeTime;
                room.PlaybackRate = safeRate;
                room.StateUpdatedAtUtc = DateTime.UtcNow;
                room.LastActivityUtc = DateTime.UtcNow;

                if (safeAction == "play") room.IsPlaying = true;
                else if (safeAction == "pause") room.IsPlaying = false;

                syncPayload = new
                {
                    action = safeAction,
                    isPlaying = room.IsPlaying,
                    positionSeconds = Math.Round(room.PositionSeconds, 2),
                    playbackRate = room.PlaybackRate,
                    actor = participant.Username
                };
            }

            await Clients.OthersInGroup(room.Code).SendAsync("PlaybackSynced", syncPayload);
        }

        public async Task RequestResync(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object payload;
            lock (room.SyncLock)
            {
                var participant = room.Participants.FirstOrDefault(p => p.ConnectionId == Context.ConnectionId);
                if (participant == null) return;

                payload = new
                {
                    action = "resync",
                    isPlaying = room.IsPlaying,
                    positionSeconds = Math.Round(room.GetEffectivePositionSeconds(), 2),
                    playbackRate = room.PlaybackRate,
                    actor = "Синхронізація"
                };
            }

            await Clients.Caller.SendAsync("PlaybackSynced", payload);
        }

        public async Task HostHeartbeat(string roomCode, double timeSeconds, double playbackRate, bool isPlaying)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("hb", 1500)) return;

            object? payload = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null || !p.IsHost) return;

                double safeTime = Math.Max(0, double.IsFinite(timeSeconds) ? timeSeconds : 0);
                double safeRate = Math.Clamp(double.IsFinite(playbackRate) ? playbackRate : 1.0, 0.5, 2.0);
                room.PositionSeconds = safeTime;
                room.PlaybackRate = safeRate;
                room.IsPlaying = isPlaying;
                room.StateUpdatedAtUtc = DateTime.UtcNow;
                room.LastActivityUtc = DateTime.UtcNow;

                payload = new
                {
                    timeSeconds = Math.Round(safeTime, 2),
                    playbackRate = safeRate,
                    isPlaying,
                    sentAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
            }

            if (payload != null)
                await Clients.OthersInGroup(room.Code).SendAsync("DriftCheck", payload);
        }

        public async Task ChangeVideo(string roomCode, string sourceType, int? mediaItemId, string title, string videoUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? safeUrl = NormalizeSafeVideoUrl(videoUrl);
            if (safeUrl == null)
            {
                await Clients.Caller.SendAsync("RoomToast", "Некоректне посилання на відео (дозволено http/https або каталог).");
                return;
            }

            object? videoPayload = null;
            WatchChatMessage? sysMsg = null;
            bool denied = false;
            bool stoppedScreenShare = false;

            lock (room.SyncLock)
            {
                var participant = room.Participants.FirstOrDefault(p => p.ConnectionId == Context.ConnectionId);
                if (participant == null || !IsHostOrAdmin(room, participant))
                {
                    denied = true;
                }
                else
                {
                    if (!string.IsNullOrEmpty(room.ScreenStreamerConnectionId))
                    {
                        room.ClearScreenShare();
                        stoppedScreenShare = true;
                    }
                    room.SourceType = NormalizeSourceType(sourceType, safeUrl);
                    room.MediaItemId = mediaItemId;
                    room.VideoTitle = NormalizeVideoTitle(title, "Нове відео");
                    room.VideoUrl = safeUrl;
                    room.IsPlaying = true;
                    room.PositionSeconds = 0;
                    room.StateUpdatedAtUtc = DateTime.UtcNow;
                    room.LastActivityUtc = DateTime.UtcNow;

                    string role = participant.IsHost ? "Хост" : "Адміністратор";
                    room.AddChat("Система", $"{role} {participant.Username} увімкнув: «{room.VideoTitle}»", isSystem: true);
                    sysMsg = room.Chat[^1];

                    videoPayload = new
                    {
                        sourceType = room.SourceType,
                        mediaItemId = room.MediaItemId,
                        videoTitle = room.VideoTitle,
                        videoUrl = room.VideoUrl,
                        isPlaying = true,
                        positionSeconds = 0.0,
                        playbackRate = room.PlaybackRate
                    };
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Змінювати відеоджерело може лише хост кімнати або адміністратор сайту.");
                return;
            }
            if (stoppedScreenShare)
                await Clients.Group(room.Code).SendAsync("ScreenShareStopped", new { reason = "Перемкнено на інше відео." });
            if (videoPayload != null) await Clients.Group(room.Code).SendAsync("VideoChanged", videoPayload);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task AddToQueue(string roomCode, string sourceType, int? mediaItemId, string title, string videoUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? safeUrl = NormalizeSafeVideoUrl(videoUrl);
            if (safeUrl == null)
            {
                await Clients.Caller.SendAsync("RoomToast", "Некоректне посилання для черги.");
                return;
            }

            object? queueDto = null;
            WatchChatMessage? sysMsg = null;
            string? toastErr = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                if (!p.IsHost && !room.AllowEveryoneControl) toastErr = "Додавати відео в чергу може лише хост.";
                else if (room.Queue.Count >= 50) toastErr = "У черзі максимум 50 відео.";
                else
                {
                    var item = new WatchQueueItem
                    {
                        SourceType = NormalizeSourceType(sourceType, safeUrl),
                        MediaItemId = mediaItemId,
                        Title = NormalizeVideoTitle(title, "Відео з черги"),
                        VideoUrl = safeUrl,
                        AddedBy = p.Username
                    };
                    room.Queue.Add(item);
                    room.LastActivityUtc = DateTime.UtcNow;
                    room.AddChat("Система", $"{p.Username} додав у чергу: «{item.Title}»", isSystem: true);
                    sysMsg = room.Chat[^1];
                    queueDto = room.QueueDto();
                }
            }

            if (toastErr != null) { await Clients.Caller.SendAsync("RoomToast", toastErr); return; }
            if (queueDto != null) await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task RemoveFromQueue(string roomCode, string itemId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(itemId)) return;

            object queueDto;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || (!p.IsHost && !room.AllowEveryoneControl)) return;

                room.Queue.RemoveAll(q => q.Id == itemId);
                room.LastActivityUtc = DateTime.UtcNow;
                queueDto = room.QueueDto();
            }

            await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
        }

        public async Task PlayFromQueue(string roomCode, string itemId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? videoPayload = null;
            object? queueDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || (!p.IsHost && !room.AllowEveryoneControl)) return;

                var item = string.IsNullOrEmpty(itemId)
                    ? room.Queue.FirstOrDefault()
                    : room.Queue.FirstOrDefault(q => q.Id == itemId);
                if (item == null) return;

                room.Queue.Remove(item);
                room.SourceType = item.SourceType;
                room.MediaItemId = item.MediaItemId;
                room.VideoTitle = item.Title;
                room.VideoUrl = item.VideoUrl;
                room.IsPlaying = true;
                room.PositionSeconds = 0;
                room.StateUpdatedAtUtc = DateTime.UtcNow;
                room.LastActivityUtc = DateTime.UtcNow;

                room.AddChat("Система", $"Запущено з черги: «{item.Title}»", isSystem: true);
                sysMsg = room.Chat[^1];

                videoPayload = new
                {
                    sourceType = room.SourceType,
                    mediaItemId = room.MediaItemId,
                    videoTitle = room.VideoTitle,
                    videoUrl = room.VideoUrl,
                    isPlaying = true,
                    positionSeconds = 0.0,
                    playbackRate = room.PlaybackRate
                };
                queueDto = room.QueueDto();
            }

            if (videoPayload != null)
            {
                await Clients.Group(room.Code).SendAsync("VideoChanged", videoPayload);
                await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
                if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
        }

        public async Task PlayNextFromQueue(string roomCode)
        {
            await PlayFromQueue(roomCode, string.Empty);
        }

        public async Task ClearQueue(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? queueDto = null;
            WatchChatMessage? sysMsg = null;
            bool denied = false;
            bool empty = false;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || !IsHostOrAdmin(room, p))
                {
                    denied = true;
                }
                else if (room.Queue.Count == 0)
                {
                    empty = true;
                }
                else
                {
                    room.Queue.Clear();
                    room.LastActivityUtc = DateTime.UtcNow;
                    string role = p.IsHost ? "Хост" : "Адміністратор";
                    room.AddChat("Система", $"{role} {p.Username} очистив чергу відео", isSystem: true);
                    sysMsg = room.Chat[^1];
                    queueDto = room.QueueDto();
                }
            }

            if (denied)
            {
                await Clients.Caller.SendAsync("RoomToast", "Очищати чергу відео може лише хост кімнати або адміністратор сайту.");
                return;
            }
            if (empty)
            {
                await Clients.Caller.SendAsync("RoomToast", "Черга відео вже порожня.");
                return;
            }

            if (queueDto != null) await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task VoteQueueItem(string roomCode, string itemId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(itemId)) return;

            object? queueDto = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                var item = room.Queue.FirstOrDefault(q => q.Id == itemId);
                if (item == null) return;

                if (!item.VoterUserIds.Add(p.UserId))
                    item.VoterUserIds.Remove(p.UserId);

                var sorted = room.Queue.OrderByDescending(q => q.VoterUserIds.Count).ToList();
                room.Queue.Clear();
                room.Queue.AddRange(sorted);
                room.LastActivityUtc = DateTime.UtcNow;
                queueDto = room.QueueDto();
            }

            if (queueDto != null)
                await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
        }

        #endregion

        #region Chat & Reactions

        public async Task NotifyTyping(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("typing", 1500)) return;

            string sender;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                sender = p.Username;
            }

            await Clients.OthersInGroup(room.Code).SendAsync("UserTyping", sender);
        }

        public async Task SendChat(string roomCode, string text)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(text) || !AllowRate("chat", 350)) return;

            string trimmed = text.Trim();
            if (trimmed.Length > MaxChatChars) trimmed = trimmed[..MaxChatChars];

            WatchChatMessage msg;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat(p.Username, trimmed, isSystem: false, isHost: p.IsHost, senderBadge: p.Badge);
                msg = room.Chat[^1];
            }

            await Clients.Group(room.Code).SendAsync("ChatMessage", msg);
        }

        public async Task SendReaction(string roomCode, string emoji)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(emoji) || !AllowRate("react", 350)) return;

            string sender;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                sender = p.Username;
                room.LastActivityUtc = DateTime.UtcNow;
            }

            string clean = emoji.Trim();
            if (clean.Length > 8) clean = clean[..8];
            await Clients.Group(room.Code).SendAsync("ReactionReceived", new { sender, emoji = clean });
        }

        #endregion

        #region Movie Tinder (Blind Roulette)

        public async Task AddRouletteCandidate(string roomCode, string sourceType, int? mediaItemId, string title, string videoUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? safeUrl = NormalizeSafeVideoUrl(videoUrl);
            if (safeUrl == null)
            {
                await Clients.Caller.SendAsync("RoomToast", "Некоректне посилання на відео для рулетки.");
                return;
            }

            object? rouletteDto = null;
            WatchChatMessage? sysMsg = null;
            string? err = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                if (room.RoulettePhase == "swiping")
                {
                    err = "Зараз іде голосування — скиньте рулетку, щоб додати нові варіанти.";
                }
                else if (room.RouletteCandidates.Count >= 18)
                {
                    err = "Максимум 18 варіантів у рулетці.";
                }
                else
                {
                    var cand = new WatchRouletteCandidate
                    {
                        SourceType = NormalizeSourceType(sourceType, safeUrl),
                        MediaItemId = mediaItemId,
                        Title = NormalizeVideoTitle(title, "Варіант фільму"),
                        VideoUrl = safeUrl,
                        AddedBy = p.Username,
                        AddedByUserId = p.UserId
                    };
                    room.RouletteCandidates.Add(cand);
                    room.RoulettePhase = "lobby";
                    room.RouletteWinnerId = string.Empty;
                    room.RouletteExactMatch = false;
                    room.LastActivityUtc = DateTime.UtcNow;

                    room.AddChat("Система", $"🎲 {p.Username} запропонував у рулетку: «{cand.Title}»", isSystem: true);
                    sysMsg = room.Chat[^1];
                    rouletteDto = room.RouletteDto();
                }
            }

            if (err != null) { await Clients.Caller.SendAsync("RoomToast", err); return; }
            if (rouletteDto != null) await Clients.Group(room.Code).SendAsync("RouletteUpdated", rouletteDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task RemoveRouletteCandidate(string roomCode, string candidateId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(candidateId)) return;

            object? rouletteDto = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                var c = room.RouletteCandidates.FirstOrDefault(x => x.Id == candidateId);
                if (c == null) return;
                if (!p.IsHost && c.AddedByUserId != p.UserId) return;

                room.RouletteCandidates.Remove(c);
                if (room.RouletteWinnerId == candidateId) room.RouletteWinnerId = string.Empty;
                rouletteDto = room.RouletteDto();
            }

            if (rouletteDto != null) await Clients.Group(room.Code).SendAsync("RouletteUpdated", rouletteDto);
        }

        public async Task StartRouletteSwipe(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? rouletteDto = null;
            WatchChatMessage? sysMsg = null;
            string? err = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                if (!p.IsHost && !room.AllowEveryoneControl) { err = "Запустити свайп може хост кімнати."; }
                else if (room.RouletteCandidates.Count < 2) { err = "Додайте хоча б 2 варіанти в рулетку."; }
                else
                {
                    foreach (var c in room.RouletteCandidates) { c.Likes.Clear(); c.Dislikes.Clear(); }
                    room.RoulettePhase = "swiping";
                    room.RouletteWinnerId = string.Empty;
                    room.RouletteExactMatch = false;
                    room.LastActivityUtc = DateTime.UtcNow;

                    room.AddChat("Система", "🎲 Запущено сліпу рулетку (Movie Tinder)! Відкрийте «Рулетка» і свайпайте варіанти.", isSystem: true);
                    sysMsg = room.Chat[^1];
                    rouletteDto = room.RouletteDto();
                }
            }

            if (err != null) { await Clients.Caller.SendAsync("RoomToast", err); return; }
            if (rouletteDto != null) await Clients.Group(room.Code).SendAsync("RouletteUpdated", rouletteDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task CastRouletteSwipe(string roomCode, string candidateId, bool liked)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(candidateId)) return;

            object? rouletteDto = null;
            WatchChatMessage? winMsg = null;
            int actorUserId = 0;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || room.RoulettePhase != "swiping") return;
                var c = room.RouletteCandidates.FirstOrDefault(x => x.Id == candidateId);
                if (c == null) return;

                actorUserId = p.UserId;
                if (liked) { c.Likes.Add(p.UserId); c.Dislikes.Remove(p.UserId); }
                else { c.Dislikes.Add(p.UserId); c.Likes.Remove(p.UserId); }
                room.LastActivityUtc = DateTime.UtcNow;

                var activeUserIds = room.Participants.Select(x => x.UserId).Distinct().ToHashSet();
                int totalUsers = Math.Max(1, activeUserIds.Count);

                // Instant 100% unanimous match
                if (liked && c.Likes.Count(id => activeUserIds.Contains(id)) >= totalUsers)
                {
                    room.RoulettePhase = "result";
                    room.RouletteWinnerId = c.Id;
                    room.RouletteExactMatch = true;
                    room.AddChat("Система", $"💘 100% ЗБІГ у рулетці! Усі обрали: «{c.Title}»", isSystem: true);
                    winMsg = room.Chat[^1];
                }
                else
                {
                    bool allDone = room.RouletteCandidates.All(cand =>
                        activeUserIds.All(uid => cand.Likes.Contains(uid) || cand.Dislikes.Contains(uid)));

                    if (allDone && room.RouletteCandidates.Count > 0)
                    {
                        var winner = room.RouletteCandidates
                            .OrderByDescending(x => x.Likes.Count(id => activeUserIds.Contains(id)))
                            .ThenBy(x => x.Dislikes.Count(id => activeUserIds.Contains(id)))
                            .First();
                        room.RoulettePhase = "result";
                        room.RouletteWinnerId = winner.Id;
                        room.RouletteExactMatch = winner.Likes.Count(id => activeUserIds.Contains(id)) >= totalUsers;
                        room.AddChat("Система", $"🎲 Рулетка обрала переможця: «{winner.Title}» ({winner.Likes.Count}/{totalUsers} ❤️)", isSystem: true);
                        winMsg = room.Chat[^1];
                    }
                }

                rouletteDto = room.RouletteDto();
            }

            TrackActivityInBackground(actorUserId, rouletteSwipes: 1);
            if (rouletteDto != null) await Clients.Group(room.Code).SendAsync("RouletteUpdated", rouletteDto);
            if (winMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", winMsg);
        }

        public async Task ResetRoulette(string roomCode, bool clearAll)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? rouletteDto = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || (!p.IsHost && !room.AllowEveryoneControl)) return;

                if (clearAll) room.RouletteCandidates.Clear();
                else foreach (var c in room.RouletteCandidates) { c.Likes.Clear(); c.Dislikes.Clear(); }
                room.RoulettePhase = "lobby";
                room.RouletteWinnerId = string.Empty;
                room.RouletteExactMatch = false;
                rouletteDto = room.RouletteDto();
            }

            if (rouletteDto != null) await Clients.Group(room.Code).SendAsync("RouletteUpdated", rouletteDto);
        }

        public async Task PlayRouletteWinner(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? videoPayload = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || (!p.IsHost && !room.AllowEveryoneControl)) return;

                var winner = room.RouletteCandidates.FirstOrDefault(c => c.Id == room.RouletteWinnerId)
                             ?? room.RouletteCandidates.OrderByDescending(c => c.Likes.Count).FirstOrDefault();
                if (winner == null) return;

                room.SourceType = winner.SourceType;
                room.MediaItemId = winner.MediaItemId;
                room.VideoTitle = winner.Title;
                room.VideoUrl = winner.VideoUrl;
                room.IsPlaying = true;
                room.PositionSeconds = 0;
                room.StateUpdatedAtUtc = DateTime.UtcNow;
                room.LastActivityUtc = DateTime.UtcNow;

                room.AddChat("Система", $"🎬 Запущено переможця рулетки: «{winner.Title}»", isSystem: true);
                sysMsg = room.Chat[^1];

                videoPayload = new
                {
                    sourceType = room.SourceType,
                    mediaItemId = room.MediaItemId,
                    videoTitle = room.VideoTitle,
                    videoUrl = room.VideoUrl,
                    isPlaying = true,
                    positionSeconds = 0.0,
                    playbackRate = room.PlaybackRate
                };
            }

            if (videoPayload != null) await Clients.Group(room.Code).SendAsync("VideoChanged", videoPayload);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        #endregion

        #region Shared Moments, Ratings & Polls

        public async Task SaveWatchMoment(string roomCode, double timeSeconds, string caption, string emoji, string? frameDataUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("moment", 2000)) return;

            object? momentsDto = null;
            WatchChatMessage? sysMsg = null;
            int actorUserId = 0;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;

                actorUserId = p.UserId;
                int totalSec = Math.Max(0, (int)Math.Floor(double.IsFinite(timeSeconds) ? timeSeconds : 0));
                int h = totalSec / 3600, m = (totalSec % 3600) / 60, s = totalSec % 60;
                string tLabel = h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";

                string cleanCaption = (caption ?? string.Empty).Trim();
                if (cleanCaption.Length > 180) cleanCaption = cleanCaption[..180];
                if (string.IsNullOrEmpty(cleanCaption)) cleanCaption = "Топ момент!";

                string cleanEmoji = string.IsNullOrWhiteSpace(emoji) ? "🎬" : emoji.Trim();
                if (cleanEmoji.Length > 6) cleanEmoji = cleanEmoji[..6];

                string safeFrame = string.Empty;
                if (!string.IsNullOrWhiteSpace(frameDataUrl) &&
                    frameDataUrl.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase) &&
                    frameDataUrl.Length <= 85_000)
                {
                    safeFrame = frameDataUrl;
                }

                var moment = new WatchMoment
                {
                    UserId = p.UserId,
                    Author = p.Username,
                    TimeSeconds = totalSec,
                    TimeLabel = tLabel,
                    Caption = cleanCaption,
                    Emoji = cleanEmoji,
                    FrameDataUrl = safeFrame,
                    CreatedAt = DateTime.Now.ToString("HH:mm")
                };

                room.Moments.Insert(0, moment);
                if (room.Moments.Count > 30) room.Moments.RemoveAt(room.Moments.Count - 1);
                room.LastActivityUtc = DateTime.UtcNow;

                room.AddChat("Система", $"📸 {p.Username} зберіг момент {tLabel}: {cleanEmoji} {cleanCaption}", isSystem: true);
                sysMsg = room.Chat[^1];
                momentsDto = room.MomentsDto();
            }

            TrackActivityInBackground(actorUserId, momentsSaved: 1);
            if (momentsDto != null) await Clients.Group(room.Code).SendAsync("MomentsUpdated", momentsDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task DeleteWatchMoment(string roomCode, string momentId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(momentId)) return;

            object? momentsDto = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                var m = room.Moments.FirstOrDefault(x => x.Id == momentId);
                if (m == null || (!p.IsHost && m.UserId != p.UserId)) return;
                room.Moments.Remove(m);
                momentsDto = room.MomentsDto();
            }

            if (momentsDto != null) await Clients.Group(room.Code).SendAsync("MomentsUpdated", momentsDto);
        }

        public async Task SubmitRoomRating(string roomCode, int score)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? ratingsDto = null;
            WatchChatMessage? sysMsg = null;
            int? ratedMediaId = null;
            int ratedUserId = 0;
            int clamped = Math.Clamp(score, 1, 10);

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;

                ratedUserId = p.UserId;
                ratedMediaId = room.MediaItemId;

                room.Ratings[p.UserId] = new WatchRatingEntry
                {
                    UserId = p.UserId,
                    Username = p.Username,
                    Score = clamped
                };
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", $"⭐ {p.Username} оцінив «{room.VideoTitle}» на {clamped}/10", isSystem: true);
                sysMsg = room.Chat[^1];
                ratingsDto = room.RatingsDto();
            }

            if (ratedUserId > 0)
            {
                TrackActivityInBackground(ratedUserId, ratingsSubmitted: 1);
                if (ratedMediaId.HasValue && ratedMediaId.Value > 0)
                {
                    int mId = ratedMediaId.Value;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var scope = _scopeFactory.CreateScope();
                            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                            var existing = await db.MediaRoomRatings.FirstOrDefaultAsync(r => r.MediaItemId == mId && r.UserId == ratedUserId);
                            if (existing == null)
                            {
                                db.MediaRoomRatings.Add(new MediaRoomRating
                                {
                                    MediaItemId = mId,
                                    UserId = ratedUserId,
                                    Score = clamped,
                                    UpdatedAt = DateTime.Now
                                });
                            }
                            else
                            {
                                existing.Score = clamped;
                                existing.UpdatedAt = DateTime.Now;
                            }
                            await db.SaveChangesAsync();
                        }
                        catch { }
                    });
                }
            }

            if (ratingsDto != null) await Clients.Group(room.Code).SendAsync("RatingsUpdated", ratingsDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task CreatePoll(string roomCode, string question, List<string> options)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("poll", 2000)) return;

            string cleanQ = (question ?? string.Empty).Trim();
            var cleanOpts = (options ?? new List<string>())
                .Select(o => (o ?? string.Empty).Trim())
                .Where(o => !string.IsNullOrEmpty(o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();

            if (cleanQ.Length < 2 || cleanOpts.Count < 2)
            {
                await Clients.Caller.SendAsync("RoomToast", "Вкажіть питання та щонайменше 2 варіанти відповіді.");
                return;
            }
            if (cleanQ.Length > 120) cleanQ = cleanQ[..120];

            object? pollDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;

                room.ActivePoll = new WatchPoll
                {
                    Question = cleanQ,
                    Author = p.Username,
                    AuthorUserId = p.UserId,
                    Options = cleanOpts.Select(t => new WatchPollOption { Text = t.Length > 60 ? t[..60] : t }).ToList()
                };
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", $"📊 {p.Username} запустив опитування: «{cleanQ}»", isSystem: true);
                sysMsg = room.Chat[^1];
                pollDto = room.ActivePoll.ToDto();
            }

            if (pollDto != null) await Clients.Group(room.Code).SendAsync("PollUpdated", pollDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task VotePoll(string roomCode, int optionIndex)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? pollDto = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null || room.ActivePoll == null) return;
                if (optionIndex < 0 || optionIndex >= room.ActivePoll.Options.Count) return;

                foreach (var opt in room.ActivePoll.Options)
                    opt.Voters.Remove(p.UserId);
                room.ActivePoll.Options[optionIndex].Voters.Add(p.UserId);
                room.LastActivityUtc = DateTime.UtcNow;
                pollDto = room.ActivePoll.ToDto();
            }

            if (pollDto != null) await Clients.Group(room.Code).SendAsync("PollUpdated", pollDto);
        }

        public async Task ClosePoll(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            bool closed = false;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null || room.ActivePoll == null) return;
                if (!p.IsHost && room.ActivePoll.AuthorUserId != p.UserId) return;
                room.ActivePoll = null;
                closed = true;
            }

            if (closed) await Clients.Group(room.Code).SendAsync("PollUpdated", (object?)null);
        }

        #endregion

        #region Live Collaborative Cursors & Laser Telestrator

        public async Task SendCursor(string roomCode, double x, double y, bool visible)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("cursor", 25)) return;

            string name;
            string color;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                name = p.Username;
                color = PickCursorColor(p.UserId, p.ConnectionId);
            }

            double cx = Math.Clamp(double.IsFinite(x) ? x : 0, 0, 1);
            double cy = Math.Clamp(double.IsFinite(y) ? y : 0, 0, 1);

            await Clients.OthersInGroup(room.Code).SendAsync("CursorMoved", new
            {
                connectionId = Context.ConnectionId,
                username = name,
                color,
                x = Math.Round(cx, 4),
                y = Math.Round(cy, 4),
                visible
            });
        }

        public async Task SendCursorPing(string roomCode, double x, double y)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("ping", 350)) return;

            string name;
            string color;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                name = p.Username;
                color = PickCursorColor(p.UserId, p.ConnectionId);
                room.LastActivityUtc = DateTime.UtcNow;
            }

            double cx = Math.Clamp(double.IsFinite(x) ? x : 0.5, 0, 1);
            double cy = Math.Clamp(double.IsFinite(y) ? y : 0.5, 0, 1);

            await Clients.Group(room.Code).SendAsync("CursorPing", new
            {
                connectionId = Context.ConnectionId,
                username = name,
                color,
                x = Math.Round(cx, 4),
                y = Math.Round(cy, 4)
            });
        }

        public async Task SendDrawSegment(string roomCode, double x1, double y1, double x2, double y2, string? color = null)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || !AllowRate("draw", 12)) return;

            string safeColor;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                string candidate = (color ?? string.Empty).Trim();
                safeColor = SafeHexColorRegex.IsMatch(candidate)
                    ? candidate
                    : PickCursorColor(p.UserId, p.ConnectionId);
                room.LastActivityUtc = DateTime.UtcNow;
            }

            await Clients.OthersInGroup(room.Code).SendAsync("DrawSegment", new
            {
                x1 = Math.Round(Math.Clamp(double.IsFinite(x1) ? x1 : 0, 0, 1), 4),
                y1 = Math.Round(Math.Clamp(double.IsFinite(y1) ? y1 : 0, 0, 1), 4),
                x2 = Math.Round(Math.Clamp(double.IsFinite(x2) ? x2 : 0, 0, 1), 4),
                y2 = Math.Round(Math.Clamp(double.IsFinite(y2) ? y2 : 0, 0, 1), 4),
                color = safeColor
            });
        }

        public async Task ClearDrawings(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string actor;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                actor = p.Username;
                room.LastActivityUtc = DateTime.UtcNow;
            }

            await Clients.Group(room.Code).SendAsync("DrawCleared", new
            {
                actor,
                connectionId = Context.ConnectionId
            });
        }

        #endregion
    }
}
