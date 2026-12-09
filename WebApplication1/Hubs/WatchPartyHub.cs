using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using WebApplication1.Data;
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

        public WatchPartyHub(
            WatchPartyStore store,
            IServiceScopeFactory scopeFactory,
            BadgeService badges,
            AccessControlService access)
        {
            _store = store;
            _scopeFactory = scopeFactory;
            _badges = badges;
            _access = access;
        }

        private void TrackActivityInBackground(int userId, int watchRooms = 0, int voiceJoins = 0, int rouletteSwipes = 0, int momentsSaved = 0, int ratingsSubmitted = 0)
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

        private async Task<string> ResolveTopBadgeLabelAsync(int userId)
        {
            if (userId <= 0) return string.Empty;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
                if (user == null) return string.Empty;
                var dec = await _access.EvaluateUserAsync(db, user);
                var (_, top, _) = await _badges.ComputeUserBadgesAsync(db, user, dec);
                return top != null ? $"{top.Icon} {top.Title}" : string.Empty;
            }
            catch { return string.Empty; }
        }

        public async Task JoinRoom(string roomCode, int userId, string username, string? password)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null)
            {
                await Clients.Caller.SendAsync("RoomError", "Кімнату не знайдено або вона вже закрита.");
                return;
            }

            string cleanName = string.IsNullOrWhiteSpace(username) ? $"Гість #{userId}" : username.Trim();
            string topBadge = await ResolveTopBadgeLabelAsync(userId);
            object stateDto;
            List<object> participantsDto;
            WatchChatMessage joinMsg;
            bool badPass = false;

            lock (room.SyncLock)
            {
                if (!string.IsNullOrEmpty(room.Password) &&
                    room.HostUserId != userId &&
                    !string.Equals(room.Password, (password ?? "").Trim(), StringComparison.Ordinal))
                {
                    badPass = true;
                    stateDto = new { };
                    participantsDto = new();
                    joinMsg = new();
                }
                else
                {
                    room.Participants.RemoveAll(p => p.ConnectionId == Context.ConnectionId);

                    bool isHost = room.HostUserId == userId || room.Participants.Count == 0;
                    if (room.Participants.Count == 0)
                    {
                        room.HostUserId = userId;
                        room.HostName = cleanName;
                    }

                    room.Participants.Add(new WatchParticipant
                    {
                        ConnectionId = Context.ConnectionId,
                        UserId = userId,
                        Username = cleanName,
                        Badge = topBadge,
                        IsHost = isHost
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
            TrackActivityInBackground(userId, watchRooms: 1);
        }

        // === REAL-TIME WEBRTC VOICE CHAT ===
        public async Task JoinVoice(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            List<object> existingVoicePeers;
            List<object> participantsDto;
            WatchChatMessage? sysMsg = null;
            string callerName = "";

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
                TrackActivityInBackground(p.UserId, voiceJoins: 1);
                callerName = p.Username;
                room.LastActivityUtc = DateTime.UtcNow;

                if (newlyJoined)
                {
                    room.AddChat("Система", $"{p.Username} приєднався до голосового чату", isSystem: true);
                    sysMsg = room.Chat[^1];
                }

                participantsDto = room.ParticipantsDto();
            }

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
            if (room == null || string.IsNullOrWhiteSpace(targetConnectionId)) return;

            string senderName;
            lock (room.SyncLock)
            {
                var sender = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (sender == null || target == null) return;
                senderName = sender.Username;
            }

            await Clients.Client(targetConnectionId).SendAsync("VoiceSignal", new
            {
                fromConnectionId = Context.ConnectionId,
                fromUsername = senderName,
                signalType,
                payload
            });
        }

        // === PLAYBACK SYNC ===
        public async Task SyncPlayback(string roomCode, string action, double timeSeconds, double playbackRate)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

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

                if (action == "play") room.IsPlaying = true;
                else if (action == "pause") room.IsPlaying = false;

                syncPayload = new
                {
                    action,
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

        public async Task ChangeVideo(string roomCode, string sourceType, int? mediaItemId, string title, string videoUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? videoPayload = null;
            WatchChatMessage? sysMsg = null;
            bool denied = false;

            lock (room.SyncLock)
            {
                var participant = room.Participants.FirstOrDefault(p => p.ConnectionId == Context.ConnectionId);
                if (participant == null) return;
                if (!participant.IsHost && !room.AllowEveryoneControl)
                {
                    denied = true;
                }
                else
                {
                    room.SourceType = string.IsNullOrWhiteSpace(sourceType) ? "direct" : sourceType.Trim();
                    room.MediaItemId = mediaItemId;
                    room.VideoTitle = string.IsNullOrWhiteSpace(title) ? "Нове відео" : title.Trim();
                    room.VideoUrl = (videoUrl ?? "").Trim();
                    room.IsPlaying = true;
                    room.PositionSeconds = 0;
                    room.StateUpdatedAtUtc = DateTime.UtcNow;
                    room.LastActivityUtc = DateTime.UtcNow;

                    room.AddChat("Система", $"{participant.Username} увімкнув: «{room.VideoTitle}»", isSystem: true);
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
                await Clients.Caller.SendAsync("RoomToast", "Змінювати відео може лише хост кімнати.");
                return;
            }
            if (videoPayload != null) await Clients.Group(room.Code).SendAsync("VideoChanged", videoPayload);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        // === PLAYLIST / QUEUE ===
        public async Task AddToQueue(string roomCode, string sourceType, int? mediaItemId, string title, string videoUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(videoUrl)) return;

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
                    string cleanSrc = string.IsNullOrWhiteSpace(sourceType) ? "direct" : sourceType.Trim();
                    if (videoUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                        videoUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                        cleanSrc = "youtube";

                    var item = new WatchQueueItem
                    {
                        SourceType = cleanSrc,
                        MediaItemId = mediaItemId,
                        Title = string.IsNullOrWhiteSpace(title) ? "Відео в черзі" : title.Trim(),
                        VideoUrl = videoUrl.Trim(),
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
                    sourceType = room.SourceType, mediaItemId = room.MediaItemId,
                    videoTitle = room.VideoTitle, videoUrl = room.VideoUrl,
                    isPlaying = true, positionSeconds = 0.0, playbackRate = room.PlaybackRate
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
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || !p.IsHost) return;
                if (room.Queue.Count == 0) return;
                room.Queue.Clear();
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", $"Хост {p.Username} очистив чергу відео", isSystem: true);
                sysMsg = room.Chat[^1];
                queueDto = room.QueueDto();
            }

            if (queueDto != null) await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        public async Task TransferHost(string roomCode, string targetConnectionId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(targetConnectionId)) return;

            int newHostUserId = 0;
            List<object>? participantsDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (actor == null || !actor.IsHost || target == null || actor.ConnectionId == target.ConnectionId) return;

                actor.IsHost = false;
                target.IsHost = true;
                room.HostUserId = target.UserId;
                room.HostName = target.Username;
                newHostUserId = target.UserId;
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", $"{actor.Username} передав права хоста користувачу {target.Username}", isSystem: true);
                sysMsg = room.Chat[^1];
                participantsDto = room.ParticipantsDto();
            }

            if (participantsDto != null)
            {
                await Clients.Group(room.Code).SendAsync("HostChanged", newHostUserId);
                await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
                if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
        }

        public async Task KickParticipant(string roomCode, string targetConnectionId)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(targetConnectionId)) return;

            bool kicked = false;
            bool wasInVoice = false;
            List<object>? participantsDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var actor = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                var target = room.Participants.FirstOrDefault(x => x.ConnectionId == targetConnectionId);
                if (actor == null || !actor.IsHost || target == null || actor.ConnectionId == target.ConnectionId) return;

                wasInVoice = target.InVoice;
                room.Participants.Remove(target);
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", $"Хост виключив {target.Username} із кімнати", isSystem: true);
                sysMsg = room.Chat[^1];
                participantsDto = room.ParticipantsDto();
                kicked = true;
            }

            if (kicked)
            {
                _store.TryPopConnection(targetConnectionId, out _);
                await Groups.RemoveFromGroupAsync(targetConnectionId, room.Code);
                await Clients.Client(targetConnectionId).SendAsync("KickedFromRoom", "Хост виключив вас із кімнати.");
                await Clients.Group(room.Code).SendAsync("CursorLeft", targetConnectionId);
                if (wasInVoice) await Clients.Group(room.Code).SendAsync("VoiceUserLeft", targetConnectionId);
                if (participantsDto != null) await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
                if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
            }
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

                // Sort queue by votes descending (preserve insertion order on ties)
                var sorted = room.Queue.OrderByDescending(q => q.VoterUserIds.Count).ToList();
                room.Queue.Clear();
                room.Queue.AddRange(sorted);
                room.LastActivityUtc = DateTime.UtcNow;
                queueDto = room.QueueDto();
            }

            if (queueDto != null)
                await Clients.Group(room.Code).SendAsync("QueueUpdated", queueDto);
        }

        public Task PlayNextFromQueue(string roomCode) => PlayFromQueue(roomCode, "");

        public async Task NotifyTyping(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;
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
            if (room == null || string.IsNullOrWhiteSpace(text)) return;

            string trimmed = text.Trim();
            if (trimmed.Length > 400) trimmed = trimmed[..400];

            WatchChatMessage msg;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat(p.Username, trimmed, isSystem: false, isHost: p.IsHost);
                msg = room.Chat[^1];
            }

            await Clients.Group(room.Code).SendAsync("ChatMessage", msg);
        }

        public async Task SendReaction(string roomCode, string emoji)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(emoji)) return;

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


        // === MOVIE TINDER / BLIND ROULETTE ===
        public async Task AddRouletteCandidate(string roomCode, string sourceType, int? mediaItemId, string title, string videoUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null || string.IsNullOrWhiteSpace(videoUrl)) return;

            object? rouletteDto = null;
            string? err = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                if (room.RoulettePhase == "swiping")
                {
                    err = "Зараз іде голосування — дочекайтесь результату або скиньте рулетку.";
                }
                else if (room.RouletteCandidates.Count >= 18)
                {
                    err = "Максимум 18 варіантів у рулетці.";
                }
                else
                {
                    string cleanSrc = string.IsNullOrWhiteSpace(sourceType) ? "direct" : sourceType.Trim();
                    if (videoUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                        videoUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                        cleanSrc = "youtube";

                    var cand = new WatchRouletteCandidate
                    {
                        SourceType = cleanSrc,
                        MediaItemId = mediaItemId,
                        Title = string.IsNullOrWhiteSpace(title) ? "Варіант на вечір" : title.Trim(),
                        VideoUrl = videoUrl.Trim(),
                        AddedBy = p.Username,
                        AddedByUserId = p.UserId
                    };
                    room.RoulettePhase = "lobby";
                    room.RouletteWinnerId = string.Empty;
                    room.RouletteCandidates.Add(cand);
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

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || room.RoulettePhase != "swiping") return;
                var c = room.RouletteCandidates.FirstOrDefault(x => x.Id == candidateId);
                if (c == null) return;

                if (liked) { c.Likes.Add(p.UserId); c.Dislikes.Remove(p.UserId); }
                else { c.Dislikes.Add(p.UserId); c.Likes.Remove(p.UserId); }
                TrackActivityInBackground(p.UserId, rouletteSwipes: 1);

                room.LastActivityUtc = DateTime.UtcNow;

                var activeUserIds = room.Participants.Select(x => x.UserId).Distinct().ToHashSet();
                int totalUsers = Math.Max(1, activeUserIds.Count);

                // Instant 100% match check!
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
                    // Check if every participant has swiped every candidate
                    bool allDone = room.RouletteCandidates.All(cand =>
                        activeUserIds.All(uid => cand.Likes.Contains(uid) || cand.Dislikes.Contains(uid)));

                    if (allDone && room.RouletteCandidates.Count > 0)
                    {
                        int topLikes = room.RouletteCandidates.Max(x => x.Likes.Count);
                        var topPool = room.RouletteCandidates.Where(x => x.Likes.Count == topLikes).ToList();
                        var winner = topPool[Random.Shared.Next(topPool.Count)];
                        room.RoulettePhase = "result";
                        room.RouletteWinnerId = winner.Id;
                        room.RouletteExactMatch = winner.Likes.Count >= totalUsers;
                        room.AddChat("Система", $"🎲 Рулетка обрала переможця: «{winner.Title}» ({winner.Likes.Count}/{totalUsers} ❤️)", isSystem: true);
                        winMsg = room.Chat[^1];
                    }
                }

                rouletteDto = room.RouletteDto();
            }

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
                room.Ratings.Clear();

                room.AddChat("Система", $"🎬 Запущено переможця рулетки: «{winner.Title}»", isSystem: true);
                sysMsg = room.Chat[^1];
                videoPayload = new
                {
                    sourceType = room.SourceType, mediaItemId = room.MediaItemId,
                    videoTitle = room.VideoTitle, videoUrl = room.VideoUrl,
                    isPlaying = true, positionSeconds = 0.0, playbackRate = room.PlaybackRate
                };
            }

            if (videoPayload != null) await Clients.Group(room.Code).SendAsync("VideoChanged", videoPayload);
            if (sysMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }

        // === SHARED MOMENTS & POST-WATCH RATINGS ===
        public async Task SaveWatchMoment(string roomCode, double timeSeconds, string caption, string emoji, string? frameDataUrl)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            object? momentsDto = null;
            WatchChatMessage? sysMsg = null;

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;

                int totalSec = Math.Max(0, (int)Math.Floor(double.IsFinite(timeSeconds) ? timeSeconds : 0));
                int h = totalSec / 3600, m = (totalSec % 3600) / 60, s = totalSec % 60;
                string tLabel = h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";

                string cleanCaption = (caption ?? "").Trim();
                if (cleanCaption.Length > 180) cleanCaption = cleanCaption[..180];
                if (string.IsNullOrEmpty(cleanCaption)) cleanCaption = "Топ момент!";

                string cleanEmoji = string.IsNullOrWhiteSpace(emoji) ? "🎬" : emoji.Trim();
                if (cleanEmoji.Length > 6) cleanEmoji = cleanEmoji[..6];

                string safeFrame = string.Empty;
                if (!string.IsNullOrWhiteSpace(frameDataUrl) &&
                    frameDataUrl.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase) &&
                    frameDataUrl.Length <= 85000)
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
                TrackActivityInBackground(p.UserId, momentsSaved: 1);
                if (room.Moments.Count > 30) room.Moments.RemoveAt(room.Moments.Count - 1);
                room.LastActivityUtc = DateTime.UtcNow;

                room.AddChat("Система", $"📸 {p.Username} зберіг момент {tLabel}: {cleanEmoji} {cleanCaption}", isSystem: true);
                sysMsg = room.Chat[^1];
                momentsDto = room.MomentsDto();
            }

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

            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null) return;

                int clamped = Math.Clamp(score, 1, 10);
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

            int? ratedMediaId = null;
            int ratedUserId = 0;
            int ratedScore = Math.Clamp(score, 1, 10);
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p != null) { ratedUserId = p.UserId; ratedMediaId = room.MediaItemId; }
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
                                db.MediaRoomRatings.Add(new MediaRoomRating { MediaItemId = mId, UserId = ratedUserId, Score = ratedScore, UpdatedAt = DateTime.Now });
                            else
                            {
                                existing.Score = ratedScore;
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

        public async Task ToggleControlMode(string roomCode, bool allowEveryone)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            WatchChatMessage sysMsg;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(x => x.ConnectionId == Context.ConnectionId);
                if (p == null || !p.IsHost) return;

                room.AllowEveryoneControl = allowEveryone;
                room.LastActivityUtc = DateTime.UtcNow;
                room.AddChat("Система", allowEveryone
                    ? "Хост дозволив усім учасникам керувати плеєром і чергою."
                    : "Керування плеєром і чергою закріплено лише за хостом.", isSystem: true);
                sysMsg = room.Chat[^1];
            }

            await Clients.Group(room.Code).SendAsync("ControlModeChanged", allowEveryone);
            await Clients.Group(room.Code).SendAsync("ChatMessage", sysMsg);
        }


        // === LIVE COLLABORATIVE CURSORS & LASER TELESTRATOR ===
        private static readonly string[] CursorPalette =
        {
            "#f43f5e", "#38bdf8", "#22c55e", "#f59e0b", "#a855f7",
            "#ec4899", "#14b8a6", "#fb923c", "#60a5fa", "#84cc16"
        };

        private static string PickCursorColor(int userId, string connId)
        {
            int seed = userId > 0 ? userId : Math.Abs(connId.GetHashCode());
            return CursorPalette[Math.Abs(seed) % CursorPalette.Length];
        }

        public async Task SendCursor(string roomCode, double x, double y, bool visible)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? username = null;
            string color = "#38bdf8";
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                username = p.Username;
                color = PickCursorColor(p.UserId, p.ConnectionId);
            }

            double cx = Math.Clamp(double.IsFinite(x) ? x : 0, 0, 1);
            double cy = Math.Clamp(double.IsFinite(y) ? y : 0, 0, 1);

            await Clients.OthersInGroup(room.Code).SendAsync("CursorMoved", new
            {
                connectionId = Context.ConnectionId,
                username,
                color,
                x = Math.Round(cx, 4),
                y = Math.Round(cy, 4),
                visible
            });
        }

        public async Task SendCursorPing(string roomCode, double x, double y)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? username = null;
            string color = "#f43f5e";
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                username = p.Username;
                color = PickCursorColor(p.UserId, p.ConnectionId);
                room.LastActivityUtc = DateTime.UtcNow;
            }

            double cx = Math.Clamp(double.IsFinite(x) ? x : 0.5, 0, 1);
            double cy = Math.Clamp(double.IsFinite(y) ? y : 0.5, 0, 1);

            await Clients.Group(room.Code).SendAsync("CursorPing", new
            {
                connectionId = Context.ConnectionId,
                username,
                color,
                x = Math.Round(cx, 4),
                y = Math.Round(cy, 4)
            });
        }

        private static readonly System.Text.RegularExpressions.Regex SafeHexColorRegex =
            new(@"^#[0-9a-fA-F]{6}$", System.Text.RegularExpressions.RegexOptions.Compiled);

        public async Task SendDrawSegment(string roomCode, double x1, double y1, double x2, double y2, string? color = null)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string resolvedColor = "#f43f5e";
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                string? trimmed = color?.Trim();
                resolvedColor = (!string.IsNullOrEmpty(trimmed) && SafeHexColorRegex.IsMatch(trimmed))
                    ? trimmed
                    : PickCursorColor(p.UserId, p.ConnectionId);
                room.LastActivityUtc = DateTime.UtcNow;
            }

            await Clients.OthersInGroup(room.Code).SendAsync("DrawSegment", new
            {
                x1 = Math.Round(Math.Clamp(double.IsFinite(x1) ? x1 : 0, 0, 1), 4),
                y1 = Math.Round(Math.Clamp(double.IsFinite(y1) ? y1 : 0, 0, 1), 4),
                x2 = Math.Round(Math.Clamp(double.IsFinite(x2) ? x2 : 0, 0, 1), 4),
                y2 = Math.Round(Math.Clamp(double.IsFinite(y2) ? y2 : 0, 0, 1), 4),
                color = resolvedColor
            });
        }

        public async Task ClearDrawings(string roomCode)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string? username = null;
            lock (room.SyncLock)
            {
                var p = room.Participants.FirstOrDefault(u => u.ConnectionId == Context.ConnectionId);
                if (p == null) return;
                username = p.Username;
                room.LastActivityUtc = DateTime.UtcNow;
            }

            await Clients.Group(room.Code).SendAsync("DrawCleared", new
            {
                connectionId = Context.ConnectionId,
                username
            });
        }

        // === HOST AUTO-DRIFT HEARTBEAT (SILENT SYNC CHECK) ===
        public async Task HostHeartbeat(string roomCode, double timeSeconds, double playbackRate, bool isPlaying)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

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

                payload = new
                {
                    positionSeconds = Math.Round(safeTime, 2),
                    playbackRate = safeRate,
                    isPlaying
                };
            }

            if (payload != null)
                await Clients.OthersInGroup(room.Code).SendAsync("DriftCheck", payload);
        }

        // === QUICK ROOM POLLS ===
        public async Task CreatePoll(string roomCode, string question, List<string> options)
        {
            var room = _store.GetRoom(roomCode);
            if (room == null) return;

            string cleanQ = (question ?? "").Trim();
            var cleanOpts = (options ?? new List<string>())
                .Select(o => (o ?? "").Trim())
                .Where(o => !string.IsNullOrEmpty(o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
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

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            if (_store.TryPopConnection(Context.ConnectionId, out string roomCode))
            {
                var room = _store.GetRoom(roomCode);
                if (room != null)
                {
                    List<object>? participantsDto = null;
                    WatchChatMessage? leaveMsg = null;
                    WatchChatMessage? hostMsg = null;
                    bool wasInVoice = false;
                    int newHostUserId = 0;

                    lock (room.SyncLock)
                    {
                        var leaving = room.Participants.FirstOrDefault(p => p.ConnectionId == Context.ConnectionId);
                        if (leaving != null)
                        {
                            wasInVoice = leaving.InVoice;
                            room.Participants.Remove(leaving);
                            room.LastActivityUtc = DateTime.UtcNow;
                            room.AddChat("Система", $"{leaving.Username} вийшов із кімнати", isSystem: true);
                            leaveMsg = room.Chat[^1];

                            if (leaving.IsHost && room.Participants.Count > 0)
                            {
                                var nextHost = room.Participants[0];
                                nextHost.IsHost = true;
                                room.HostUserId = nextHost.UserId;
                                room.HostName = nextHost.Username;
                                newHostUserId = nextHost.UserId;
                                room.AddChat("Система", $"Новий хост кімнати: {nextHost.Username}", isSystem: true);
                                hostMsg = room.Chat[^1];
                            }

                            participantsDto = room.ParticipantsDto();
                        }
                    }

                    await Clients.Group(room.Code).SendAsync("CursorLeft", Context.ConnectionId);
                    if (wasInVoice) await Clients.Group(room.Code).SendAsync("VoiceUserLeft", Context.ConnectionId);
                    if (participantsDto != null) await Clients.Group(room.Code).SendAsync("ParticipantsUpdated", participantsDto);
                    if (leaveMsg != null) await Clients.Group(room.Code).SendAsync("ChatMessage", leaveMsg);
                    if (hostMsg != null)
                    {
                        await Clients.Group(room.Code).SendAsync("HostChanged", newHostUserId);
                        await Clients.Group(room.Code).SendAsync("ChatMessage", hostMsg);
                    }
                }
            }
            await base.OnDisconnectedAsync(exception);
        }
    }
}
