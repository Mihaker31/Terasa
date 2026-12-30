using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace WebApplication1.Services
{
    public class WatchParticipant
    {
        public string ConnectionId { get; set; } = string.Empty;
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Badge { get; set; } = string.Empty;
        public bool IsHost { get; set; }
        public bool IsAdmin { get; set; }
        public bool InVoice { get; set; }
        public bool IsMuted { get; set; }
        public string IpHash { get; set; } = string.Empty;
        public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
    }

    public class WatchChatMessage
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string Sender { get; set; } = string.Empty;
        public string SenderBadge { get; set; } = string.Empty;
        public bool IsSystem { get; set; }
        public bool IsHost { get; set; }
        public string Text { get; set; } = string.Empty;
        public string Time { get; set; } = WatchTimeHelper.CurrentKyivHHmm();
    }

    public class WatchQueueItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string SourceType { get; set; } = "direct";
        public int? MediaItemId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string VideoUrl { get; set; } = string.Empty;
        public string AddedBy { get; set; } = string.Empty;
        public HashSet<int> VoterUserIds { get; } = new();
    }

    public class WatchRouletteCandidate
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string SourceType { get; set; } = "youtube";
        public int? MediaItemId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string VideoUrl { get; set; } = string.Empty;
        public string AddedBy { get; set; } = string.Empty;
        public int AddedByUserId { get; set; }
        public HashSet<int> Likes { get; } = new();
        public HashSet<int> Dislikes { get; } = new();
    }

    public class WatchMoment
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public int UserId { get; set; }
        public string Author { get; set; } = string.Empty;
        public double TimeSeconds { get; set; }
        public string TimeLabel { get; set; } = "00:00";
        public string Caption { get; set; } = string.Empty;
        public string Emoji { get; set; } = "🎬";
        public string FrameDataUrl { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = WatchTimeHelper.CurrentKyivHHmm();
    }

    public class WatchRatingEntry
    {
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Badge { get; set; } = string.Empty;
        public int Score { get; set; }
    }

    public class WatchPollOption
    {
        public string Text { get; set; } = string.Empty;
        public HashSet<int> Voters { get; set; } = new();
    }

    public class WatchPoll
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..6];
        public string Question { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public int AuthorUserId { get; set; }
        public List<WatchPollOption> Options { get; set; } = new();
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

        public object ToDto()
        {
            var opts = Options ?? new List<WatchPollOption>();
            int total = opts.Sum(o => o.Voters?.Count ?? 0);
            return new
            {
                id = Id,
                question = Question,
                author = Author,
                authorUserId = AuthorUserId,
                totalVotes = total,
                options = opts.Select((o, idx) => new
                {
                    index = idx,
                    text = o.Text,
                    votes = o.Voters?.Count ?? 0,
                    voters = o.Voters != null ? o.Voters.ToList() : new List<int>()
                }).ToList()
            };
        }
    }

    internal static class WatchTimeHelper
    {
        private static readonly TimeZoneInfo? KyivTz = ResolveKyivTimeZone();

        private static TimeZoneInfo? ResolveKyivTimeZone()
        {
            foreach (var id in new[] { "Europe/Kyiv", "Europe/Kiev", "FLE Standard Time" })
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch { }
            }
            return null;
        }

        public static string CurrentKyivHHmm()
        {
            var now = KyivTz != null
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, KyivTz)
                : DateTime.Now;
            return now.ToString("HH:mm");
        }
    }


    public class WatchBingoCell
    {
        public string Text { get; set; } = string.Empty;
        public HashSet<string> MarkedBy { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class WatchBingoState
    {
        public bool Active { get; set; }
        public string Theme { get; set; } = string.Empty;
        public List<WatchBingoCell> Cells { get; } = new();
        public string WinnerName { get; set; } = string.Empty;
        public int[]? WinningLine { get; set; }
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

        private static readonly int[][] WinLines =
        {
            new[] { 0, 1, 2 }, new[] { 3, 4, 5 }, new[] { 6, 7, 8 },
            new[] { 0, 3, 6 }, new[] { 1, 4, 7 }, new[] { 2, 5, 8 },
            new[] { 0, 4, 8 }, new[] { 2, 4, 6 }
        };

        public int[]? FindCompletedLine()
        {
            if (Cells.Count < 9) return null;
            foreach (var line in WinLines)
            {
                if (Cells[line[0]].MarkedBy.Count > 0 &&
                    Cells[line[1]].MarkedBy.Count > 0 &&
                    Cells[line[2]].MarkedBy.Count > 0)
                {
                    return line;
                }
            }
            return null;
        }

        public object ToDto() => new
        {
            active = Active,
            theme = Theme,
            winnerName = WinnerName,
            winningLine = WinningLine,
            markedCount = Cells.Count(c => c.MarkedBy.Count > 0),
            cells = Cells.Select((c, idx) => new
            {
                index = idx,
                text = c.Text,
                marked = c.MarkedBy.Count > 0,
                markedBy = c.MarkedBy.Take(8).ToList()
            }).ToList()
        };
    }

    public class WatchHeatPoint
    {
        public double TimeSeconds { get; set; }
        public string Emoji { get; set; } = "🔥";
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public class WatchRoom
    {
        private const int MaxChatHistory = 100;
        private const double MaxExtrapolatedElapsedSeconds = 6 * 3600; // 6 hours cap against abandoned timers

        public object SyncLock { get; } = new();
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int HostUserId { get; set; }
        public string HostName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public bool IsPublic { get; set; } = true;
        public bool AllowEveryoneControl { get; set; } = false;

        public string SourceType { get; set; } = "direct";
        public int? MediaItemId { get; set; }
        public string VideoTitle { get; set; } = "Оберіть відео для перегляду";
        public string VideoUrl { get; set; } = string.Empty;

        public bool IsPlaying { get; set; } = false;
        public double PositionSeconds { get; set; } = 0;
        public double PlaybackRate { get; set; } = 1.0;
        public DateTime StateUpdatedAtUtc { get; set; } = DateTime.UtcNow;

        // Live WebRTC Screen / Tab Stream (host broadcasts ad-free tab with audio to all viewers)
        public string? ScreenStreamerConnectionId { get; set; }
        public string ScreenStreamerName { get; set; } = string.Empty;
        public string ScreenStreamTitle { get; set; } = string.Empty;
        public bool ScreenStreamHasAudio { get; set; } = false;
        public string ScreenStreamQuality { get; set; } = "1080p30";
        public DateTime? ScreenStreamStartedAtUtc { get; set; }

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

        public List<WatchParticipant> Participants { get; } = new();
        public List<WatchChatMessage> Chat { get; } = new();
        public List<WatchQueueItem> Queue { get; } = new();

        // Movie Tinder / Blind Roulette
        public string RoulettePhase { get; set; } = "lobby"; // lobby | swiping | result
        public string RouletteWinnerId { get; set; } = string.Empty;
        public bool RouletteExactMatch { get; set; } = false;
        public List<WatchRouletteCandidate> RouletteCandidates { get; } = new();

        // Shared Moments, Polls & Post-Watch Ratings
        public List<WatchMoment> Moments { get; } = new();
        public WatchPoll? ActivePoll { get; set; }
        public Dictionary<int, WatchRatingEntry> Ratings { get; } = new();
        public WatchBingoState Bingo { get; } = new();
        public List<WatchHeatPoint> HeatPoints { get; } = new();

        // Room-scoped Ban List
        public HashSet<int> BannedUserIds { get; } = new();
        public HashSet<string> BannedConnectionIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> BannedIpHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsBanned(int userId, string connectionId, string? ipHash)
        {
            if (userId > 0 && BannedUserIds.Contains(userId)) return true;
            if (!string.IsNullOrEmpty(connectionId) && BannedConnectionIds.Contains(connectionId)) return true;
            if (!string.IsNullOrEmpty(ipHash) && BannedIpHashes.Contains(ipHash)) return true;
            return false;
        }

        public void BanParticipant(WatchParticipant participant)
        {
            if (participant.UserId > 0) BannedUserIds.Add(participant.UserId);
            if (!string.IsNullOrEmpty(participant.ConnectionId)) BannedConnectionIds.Add(participant.ConnectionId);
            if (!string.IsNullOrEmpty(participant.IpHash)) BannedIpHashes.Add(participant.IpHash);
        }

        public bool DeleteChatMessage(string messageId)
        {
            if (string.IsNullOrWhiteSpace(messageId)) return false;
            var msg = Chat.FirstOrDefault(m => string.Equals(m.Id, messageId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (msg == null) return false;
            Chat.Remove(msg);
            return true;
        }

        public bool VerifyPassword(string? candidate)
        {
            if (string.IsNullOrEmpty(Password)) return true;
            string clean = (candidate ?? string.Empty).Trim();
            byte[] expectedBytes = Encoding.UTF8.GetBytes(Password);
            byte[] candidateBytes = Encoding.UTF8.GetBytes(clean);
            return CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);
        }

        public double GetEffectivePositionSeconds()
        {
            double basePos = double.IsFinite(PositionSeconds) ? Math.Max(0, PositionSeconds) : 0;
            if (!IsPlaying) return basePos;

            double rate = double.IsFinite(PlaybackRate) ? Math.Clamp(PlaybackRate, 0.5, 2.0) : 1.0;
            double elapsed = (DateTime.UtcNow - StateUpdatedAtUtc).TotalSeconds;
            if (!double.IsFinite(elapsed) || elapsed <= 0) return basePos;

            return basePos + Math.Min(elapsed, MaxExtrapolatedElapsedSeconds) * rate;
        }

        public WatchChatMessage AddChat(
            string sender,
            string text,
            bool isSystem = false,
            bool isHost = false,
            string senderBadge = "")
        {
            var msg = new WatchChatMessage
            {
                Sender = string.IsNullOrWhiteSpace(sender) ? "Система" : sender.Trim(),
                SenderBadge = senderBadge ?? string.Empty,
                Text = (text ?? string.Empty).Trim(),
                IsSystem = isSystem,
                IsHost = isHost,
                Time = WatchTimeHelper.CurrentKyivHHmm()
            };
            Chat.Add(msg);
            if (Chat.Count > MaxChatHistory)
                Chat.RemoveRange(0, Chat.Count - MaxChatHistory);
            return msg;
        }

        public List<object> QueueDto() =>
            Queue.Select(q => (object)new
            {
                q.Id,
                q.SourceType,
                q.MediaItemId,
                q.Title,
                q.VideoUrl,
                q.AddedBy,
                votes = q.VoterUserIds.Count,
                voters = q.VoterUserIds.ToList()
            }).ToList();

        public List<object> ParticipantsDto() =>
            Participants.Select(p => (object)new
            {
                p.ConnectionId,
                p.UserId,
                p.Username,
                p.Badge,
                p.IsHost,
                p.IsAdmin,
                p.InVoice,
                p.IsMuted
            }).ToList();

        public object RouletteDto()
        {
            var activeUserIds = Participants.Select(p => p.UserId).Distinct().ToHashSet();
            int uniqueUsers = Math.Max(1, activeUserIds.Count);

            return new
            {
                phase = RoulettePhase,
                winnerId = RouletteWinnerId,
                exactMatch = RouletteExactMatch,
                participantsCount = uniqueUsers,
                candidates = RouletteCandidates.Select(c =>
                {
                    int activeLikes = activeUserIds.Count > 0
                        ? c.Likes.Count(id => activeUserIds.Contains(id))
                        : c.Likes.Count;
                    int activeDislikes = activeUserIds.Count > 0
                        ? c.Dislikes.Count(id => activeUserIds.Contains(id))
                        : c.Dislikes.Count;

                    return new
                    {
                        c.Id,
                        c.SourceType,
                        c.MediaItemId,
                        c.Title,
                        c.VideoUrl,
                        c.AddedBy,
                        c.AddedByUserId,
                        likesCount = activeLikes,
                        dislikesCount = activeDislikes,
                        likedBy = c.Likes.ToList(),
                        dislikedBy = c.Dislikes.ToList(),
                        matchPercent = Math.Min(100, (int)Math.Round(activeLikes * 100.0 / uniqueUsers))
                    };
                }).ToList()
            };
        }

        public List<object> MomentsDto() =>
            Moments.Select(m => (object)new
            {
                m.Id,
                m.UserId,
                m.Author,
                m.TimeSeconds,
                m.TimeLabel,
                m.Caption,
                m.Emoji,
                m.FrameDataUrl,
                m.CreatedAt
            }).ToList();

        public object RatingsDto()
        {
            var list = Ratings.Values.OrderByDescending(r => r.Score).ToList();
            double avg = list.Count > 0 ? Math.Round(list.Average(r => r.Score), 1) : 0;
            return new
            {
                average = avg,
                count = list.Count,
                entries = list.Select(r => new { r.UserId, r.Username, r.Badge, r.Score }).ToList()
            };
        }


        public object BingoDto() => Bingo.ToDto();

        public object HeatDto()
        {
            var points = HeatPoints.TakeLast(400).ToList();
            return new
            {
                total = points.Count,
                points = points.Select(h => new
                {
                    timeSeconds = Math.Round(h.TimeSeconds, 1),
                    emoji = h.Emoji
                }).ToList()
            };
        }

        public void ClearScreenShare()
        {
            ScreenStreamerConnectionId = null;
            ScreenStreamerName = string.Empty;
            ScreenStreamTitle = string.Empty;
            ScreenStreamHasAudio = false;
            ScreenStreamQuality = "1080p30";
            ScreenStreamStartedAtUtc = null;
        }

        public object ScreenShareDto() => new
        {
            active = !string.IsNullOrEmpty(ScreenStreamerConnectionId),
            streamerConnectionId = ScreenStreamerConnectionId ?? string.Empty,
            streamerName = ScreenStreamerName,
            title = ScreenStreamTitle,
            hasAudio = ScreenStreamHasAudio,
            quality = ScreenStreamQuality,
            startedAtUtc = ScreenStreamStartedAtUtc
        };

        public object ToStateDto() => new
        {
            code = Code,
            name = Name,
            hostUserId = HostUserId,
            hostName = HostName,
            isPublic = IsPublic,
            hasPassword = !string.IsNullOrEmpty(Password),
            allowEveryoneControl = AllowEveryoneControl,
            sourceType = SourceType,
            mediaItemId = MediaItemId,
            videoTitle = VideoTitle,
            videoUrl = VideoUrl,
            isPlaying = IsPlaying,
            positionSeconds = Math.Round(GetEffectivePositionSeconds(), 2),
            playbackRate = PlaybackRate,
            screenShare = ScreenShareDto(),
            participants = ParticipantsDto(),
            chat = Chat.TakeLast(60).ToList(),
            queue = QueueDto(),
            roulette = RouletteDto(),
            moments = MomentsDto(),
            ratings = RatingsDto(),
            activePoll = ActivePoll?.ToDto(),
            bingo = BingoDto(),
            heat = HeatDto()
        };
    }

    public class WatchPartyStore
    {
        private const int MaxTotalRooms = 500;
        private const int MaxRoomsPerHost = 5;
        private const int EmptyRoomTtlMinutes = 20;
        private const int NeverJoinedRoomTtlMinutes = 5;
        private const int IdleRoomHardTtlHours = 12;
        private const int CleanupThrottleSeconds = 30;

        private const int MaxRoomNameChars = 80;
        private const int MaxHostNameChars = 28;
        private const int MaxPasswordChars = 64;
        private const int MaxVideoTitleChars = 180;
        private const int MaxVideoUrlChars = 2048;

        private readonly ConcurrentDictionary<string, WatchRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _connectionToRoom = new();
        private long _lastCleanupTicks;

        private static string ClampText(string? raw, int maxLen, string fallback = "")
        {
            string clean = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return fallback;
            return clean.Length > maxLen ? clean[..maxLen] : clean;
        }

        private static string NormalizeSourceType(string? raw, string videoUrl)
        {
            if (videoUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                videoUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                return "youtube";
            }

            string clean = (raw ?? string.Empty).Trim().ToLowerInvariant();
            return clean is "youtube" or "catalog" or "direct" or "hls" or "embed" or "screen" ? clean : "direct";
        }

        public WatchRoom CreateRoom(
            int hostUserId,
            string hostName,
            string roomName,
            string password,
            bool isPublic,
            bool allowEveryoneControl,
            string sourceType,
            int? mediaItemId,
            string videoTitle,
            string videoUrl)
        {
            CleanupStaleRoomsIfDue(force: false);
            EnforceRoomLimits(hostUserId);

            string cleanHost = ClampText(hostName, MaxHostNameChars, "Гість");
            string cleanRoomName = ClampText(roomName, MaxRoomNameChars, $"Кімната {cleanHost}");
            string cleanPassword = ClampText(password, MaxPasswordChars);
            string cleanUrl = ClampText(videoUrl, MaxVideoUrlChars);
            string cleanTitle = ClampText(videoTitle, MaxVideoTitleChars, "Відео без назви");
            string cleanSource = NormalizeSourceType(sourceType, cleanUrl);
            var now = DateTime.UtcNow;

            var room = new WatchRoom
            {
                Name = cleanRoomName,
                HostUserId = hostUserId,
                HostName = cleanHost,
                Password = cleanPassword,
                IsPublic = isPublic,
                AllowEveryoneControl = allowEveryoneControl,
                SourceType = cleanSource,
                MediaItemId = mediaItemId,
                VideoTitle = cleanTitle,
                VideoUrl = cleanUrl,
                CreatedAtUtc = now,
                LastActivityUtc = now,
                StateUpdatedAtUtc = now
            };

            // Atomically reserve a cryptographically random room code (no check-then-act race)
            for (int attempt = 0; attempt < 32; attempt++)
            {
                string code = GenerateSecureCode(attempt < 24 ? 6 : 8);
                room.Code = code;
                if (_rooms.TryAdd(code, room))
                {
                    room.AddChat("Система", $"Кімнату «{room.Name}» створено. Код: {code}", isSystem: true);
                    return room;
                }
            }

            string fallbackCode = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            room.Code = fallbackCode;
            _rooms[fallbackCode] = room;
            room.AddChat("Система", $"Кімнату «{room.Name}» створено. Код: {fallbackCode}", isSystem: true);
            return room;
        }

        public WatchRoom? GetRoom(string code) =>
            string.IsNullOrWhiteSpace(code)
                ? null
                : (_rooms.TryGetValue(code.Trim(), out var r) ? r : null);

        public bool TryRemoveRoom(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            string norm = code.Trim().ToUpperInvariant();
            if (!_rooms.TryRemove(norm, out _)) return false;
            PurgeConnectionsForRoom(norm);
            return true;
        }

        public int GetActiveRoomsCount()
        {
            CleanupStaleRoomsIfDue(force: false);
            int count = 0;
            foreach (var r in _rooms.Values)
            {
                lock (r.SyncLock)
                {
                    if (r.Participants.Count > 0) count++;
                }
            }
            return count;
        }

        public object GetLivePresence()
        {
            CleanupStaleRoomsIfDue(force: false);
            int activeRooms = 0;
            int publicRooms = 0;
            int totalViewers = 0;
            int totalInVoice = 0;
            object? featuredRoom = null;
            int maxPublicViewers = -1;

            foreach (var r in _rooms.Values)
            {
                lock (r.SyncLock)
                {
                    if (r.Participants.Count == 0) continue;
                    activeRooms++;
                    totalViewers += r.Participants.Count;
                    totalInVoice += r.Participants.Count(p => p.InVoice);
                    if (r.IsPublic)
                    {
                        publicRooms++;
                        if (r.Participants.Count > maxPublicViewers)
                        {
                            maxPublicViewers = r.Participants.Count;
                            featuredRoom = new
                            {
                                code = r.Code,
                                name = r.Name,
                                videoTitle = r.VideoTitle,
                                participantsCount = r.Participants.Count,
                                voiceCount = r.Participants.Count(p => p.InVoice),
                                hasPassword = !string.IsNullOrEmpty(r.Password)
                            };
                        }
                    }
                }
            }

            return new
            {
                activeRoomsCount = activeRooms,
                publicRoomsCount = publicRooms,
                totalViewers,
                totalInVoice,
                featuredRoom
            };
        }

        public IEnumerable<object> ListPublicRooms()
        {
            CleanupStaleRoomsIfDue(force: false);

            // Snapshot under each room's SyncLock first so sorting never reads mutated collections
            var snapshots = new List<(
                int ParticipantsCount,
                DateTime LastActivityUtc,
                object Dto)>();

            foreach (var r in _rooms.Values)
            {
                lock (r.SyncLock)
                {
                    if (!r.IsPublic) continue;

                    int pCount = r.Participants.Count;
                    var dto = new
                    {
                        code = r.Code,
                        name = r.Name,
                        hostName = r.HostName,
                        videoTitle = r.VideoTitle,
                        sourceType = r.SourceType,
                        hasPassword = !string.IsNullOrEmpty(r.Password),
                        participantsCount = pCount,
                        voiceCount = r.Participants.Count(p => p.InVoice),
                        queueCount = r.Queue.Count,
                        isPlaying = r.IsPlaying,
                        createdAt = r.CreatedAtUtc
                    };
                    snapshots.Add((pCount, r.LastActivityUtc, dto));
                }
            }

            return snapshots
                .OrderByDescending(s => s.ParticipantsCount)
                .ThenByDescending(s => s.LastActivityUtc)
                .Select(s => s.Dto)
                .ToList();
        }

        public void MapConnection(string connectionId, string roomCode)
        {
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(roomCode)) return;
            _connectionToRoom[connectionId] = roomCode.Trim().ToUpperInvariant();
        }

        public bool TryPopConnection(string connectionId, out string roomCode)
        {
            if (string.IsNullOrWhiteSpace(connectionId))
            {
                roomCode = string.Empty;
                return false;
            }
            return _connectionToRoom.TryRemove(connectionId, out roomCode!);
        }

        public void CleanupStaleRooms()
        {
            CleanupStaleRoomsIfDue(force: true);
        }

        private void CleanupStaleRoomsIfDue(bool force)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            if (!force)
            {
                long prev = Interlocked.Read(ref _lastCleanupTicks);
                if (nowTicks - prev < TimeSpan.FromSeconds(CleanupThrottleSeconds).Ticks)
                    return;
                if (Interlocked.CompareExchange(ref _lastCleanupTicks, nowTicks, prev) != prev)
                    return;
            }
            else
            {
                Interlocked.Exchange(ref _lastCleanupTicks, nowTicks);
            }

            var now = DateTime.UtcNow;
            foreach (var kv in _rooms)
            {
                bool shouldRemove = false;
                lock (kv.Value.SyncLock)
                {
                    int pCount = kv.Value.Participants.Count;
                    double idleMinutes = (now - kv.Value.LastActivityUtc).TotalMinutes;
                    double ageMinutes = (now - kv.Value.CreatedAtUtc).TotalMinutes;

                    if (pCount == 0 && (
                        idleMinutes > EmptyRoomTtlMinutes ||
                        (kv.Value.Chat.Count <= 1 && ageMinutes > NeverJoinedRoomTtlMinutes)))
                    {
                        shouldRemove = true;
                    }
                    else if (idleMinutes > IdleRoomHardTtlHours * 60)
                    {
                        shouldRemove = true;
                    }
                }

                if (shouldRemove && _rooms.TryRemove(kv.Key, out _))
                {
                    PurgeConnectionsForRoom(kv.Key);
                }
            }

            // Clean any orphaned connection mappings pointing to removed rooms
            foreach (var connKv in _connectionToRoom)
            {
                if (!_rooms.ContainsKey(connKv.Value))
                    _connectionToRoom.TryRemove(connKv.Key, out _);
            }
        }

        private void EnforceRoomLimits(int hostUserId)
        {
            // 1. Cap rooms created by the same host (evict oldest empty room first, then oldest room)
            if (hostUserId != 0)
            {
                var hostRooms = new List<(string Code, int Participants, DateTime LastActivity)>();
                foreach (var kv in _rooms)
                {
                    lock (kv.Value.SyncLock)
                    {
                        if (kv.Value.HostUserId == hostUserId)
                            hostRooms.Add((kv.Key, kv.Value.Participants.Count, kv.Value.LastActivityUtc));
                    }
                }

                if (hostRooms.Count >= MaxRoomsPerHost)
                {
                    int toEvict = hostRooms.Count - MaxRoomsPerHost + 1;
                    var victims = hostRooms
                        .OrderBy(x => x.Participants > 0 ? 1 : 0)
                        .ThenBy(x => x.LastActivity)
                        .Take(toEvict);

                    foreach (var v in victims)
                    {
                        if (_rooms.TryRemove(v.Code, out _))
                            PurgeConnectionsForRoom(v.Code);
                    }
                }
            }

            // 2. Global memory cap: evict oldest empty/inactive rooms if ceiling is reached
            if (_rooms.Count >= MaxTotalRooms)
            {
                CleanupStaleRoomsIfDue(force: true);
                if (_rooms.Count >= MaxTotalRooms)
                {
                    var allRooms = new List<(string Code, int Participants, DateTime LastActivity)>();
                    foreach (var kv in _rooms)
                    {
                        lock (kv.Value.SyncLock)
                        {
                            allRooms.Add((kv.Key, kv.Value.Participants.Count, kv.Value.LastActivityUtc));
                        }
                    }

                    int toEvict = _rooms.Count - MaxTotalRooms + 1;
                    var victims = allRooms
                        .OrderBy(x => x.Participants)
                        .ThenBy(x => x.LastActivity)
                        .Take(toEvict);

                    foreach (var v in victims)
                    {
                        if (_rooms.TryRemove(v.Code, out _))
                            PurgeConnectionsForRoom(v.Code);
                    }
                }
            }
        }

        private void PurgeConnectionsForRoom(string roomCode)
        {
            foreach (var kv in _connectionToRoom)
            {
                if (string.Equals(kv.Value, roomCode, StringComparison.OrdinalIgnoreCase))
                    _connectionToRoom.TryRemove(kv.Key, out _);
            }
        }

        private static string GenerateSecureCode(int length)
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var buf = new char[length];
            for (int i = 0; i < length; i++)
                buf[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
            return new string(buf);
        }
    }
}
