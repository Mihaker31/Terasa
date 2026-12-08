using System.Collections.Concurrent;

namespace WebApplication1.Services
{
    public class WatchParticipant
    {
        public string ConnectionId { get; set; } = string.Empty;
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Badge { get; set; } = string.Empty;
        public bool IsHost { get; set; }
        public bool InVoice { get; set; }
        public bool IsMuted { get; set; }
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
        public string Time { get; set; } = DateTime.Now.ToString("HH:mm");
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
        public string CreatedAt { get; set; } = DateTime.Now.ToString("HH:mm");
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
            int total = Options.Sum(o => o.Voters.Count);
            return new
            {
                id = Id,
                question = Question,
                author = Author,
                authorUserId = AuthorUserId,
                totalVotes = total,
                options = Options.Select((o, idx) => new
                {
                    index = idx,
                    text = o.Text,
                    votes = o.Voters.Count,
                    voters = o.Voters.ToList()
                }).ToList()
            };
        }
    }

    public class WatchRoom
    {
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

        // Shared Moments & Post-Watch Ratings
        public List<WatchMoment> Moments { get; } = new();
        public WatchPoll? ActivePoll { get; set; }
        public Dictionary<int, WatchRatingEntry> Ratings { get; } = new();

        public double GetEffectivePositionSeconds()
        {
            if (!IsPlaying) return Math.Max(0, PositionSeconds);
            double elapsed = (DateTime.UtcNow - StateUpdatedAtUtc).TotalSeconds;
            return Math.Max(0, PositionSeconds + elapsed * PlaybackRate);
        }

        public void AddChat(string sender, string text, bool isSystem = false, bool isHost = false, string senderBadge = "")
        {
            Chat.Add(new WatchChatMessage
            {
                Sender = sender, SenderBadge = senderBadge, Text = text, IsSystem = isSystem, IsHost = isHost,
                Time = DateTime.Now.ToString("HH:mm")
            });
            if (Chat.Count > 100) Chat.RemoveRange(0, Chat.Count - 100);
        }

        public List<object> QueueDto() =>
            Queue.Select(q => (object)new
            {
                q.Id, q.SourceType, q.MediaItemId, q.Title, q.VideoUrl, q.AddedBy,
                votes = q.VoterUserIds.Count,
                voters = q.VoterUserIds.ToList()
            }).ToList();

        public List<object> ParticipantsDto() =>
            Participants.Select(p => (object)new
            {
                p.ConnectionId, p.UserId, p.Username, p.Badge, p.IsHost, p.InVoice, p.IsMuted
            }).ToList();

        public object RouletteDto()
        {
            int uniqueUsers = Math.Max(1, Participants.Select(p => p.UserId).Distinct().Count());
            return new
            {
                phase = RoulettePhase,
                winnerId = RouletteWinnerId,
                exactMatch = RouletteExactMatch,
                participantsCount = uniqueUsers,
                candidates = RouletteCandidates.Select(c => new
                {
                    c.Id, c.SourceType, c.MediaItemId, c.Title, c.VideoUrl, c.AddedBy, c.AddedByUserId,
                    likesCount = c.Likes.Count,
                    dislikesCount = c.Dislikes.Count,
                    likedBy = c.Likes.ToList(),
                    dislikedBy = c.Dislikes.ToList(),
                    matchPercent = Math.Min(100, (int)Math.Round(c.Likes.Count * 100.0 / uniqueUsers))
                }).ToList()
            };
        }

        public List<object> MomentsDto() =>
            Moments.Select(m => (object)new
            {
                m.Id, m.UserId, m.Author, m.TimeSeconds, m.TimeLabel, m.Caption, m.Emoji, m.FrameDataUrl, m.CreatedAt
            }).ToList();

        public object RatingsDto()
        {
            var list = Ratings.Values.OrderByDescending(r => r.Score).ToList();
            double avg = list.Count > 0 ? Math.Round(list.Average(r => r.Score), 1) : 0;
            return new
            {
                average = avg,
                count = list.Count,
                entries = list.Select(r => new { r.UserId, r.Username, r.Score }).ToList()
            };
        }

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
            participants = ParticipantsDto(),
            chat = Chat.TakeLast(60).ToList(),
            queue = QueueDto(),
            roulette = RouletteDto(),
            moments = MomentsDto(),
            ratings = RatingsDto(),
            activePoll = ActivePoll?.ToDto()
        };
    }

    public class WatchPartyStore
    {
        private readonly ConcurrentDictionary<string, WatchRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _connectionToRoom = new();

        public WatchRoom CreateRoom(
            int hostUserId, string hostName, string roomName, string password,
            bool isPublic, bool allowEveryoneControl, string sourceType,
            int? mediaItemId, string videoTitle, string videoUrl)
        {
            CleanupStaleRooms();
            string code = GenerateCode();
            var room = new WatchRoom
            {
                Code = code,
                Name = string.IsNullOrWhiteSpace(roomName) ? $"Кімната {hostName}" : roomName.Trim(),
                HostUserId = hostUserId,
                HostName = hostName,
                Password = (password ?? string.Empty).Trim(),
                IsPublic = isPublic,
                AllowEveryoneControl = allowEveryoneControl,
                SourceType = string.IsNullOrWhiteSpace(sourceType) ? "direct" : sourceType.Trim(),
                MediaItemId = mediaItemId,
                VideoTitle = string.IsNullOrWhiteSpace(videoTitle) ? "Відео без назви" : videoTitle.Trim(),
                VideoUrl = (videoUrl ?? string.Empty).Trim(),
                CreatedAtUtc = DateTime.UtcNow,
                LastActivityUtc = DateTime.UtcNow
            };
            room.AddChat("Система", $"Кімнату «{room.Name}» створено. Код: {code}", isSystem: true);
            _rooms[code] = room;
            return room;
        }

        public WatchRoom? GetRoom(string code) =>
            string.IsNullOrWhiteSpace(code) ? null : (_rooms.TryGetValue(code.Trim(), out var r) ? r : null);


        public object GetLivePresence()
        {
            CleanupStaleRooms();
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
            CleanupStaleRooms();
            return _rooms.Values
                .Where(r => r.IsPublic)
                .OrderByDescending(r => r.Participants.Count)
                .ThenByDescending(r => r.LastActivityUtc)
                .Select(r =>
                {
                    lock (r.SyncLock)
                    {
                        return new
                        {
                            code = r.Code, name = r.Name, hostName = r.HostName,
                            videoTitle = r.VideoTitle, sourceType = r.SourceType,
                            hasPassword = !string.IsNullOrEmpty(r.Password),
                            participantsCount = r.Participants.Count,
                            voiceCount = r.Participants.Count(p => p.InVoice),
                            queueCount = r.Queue.Count,
                            isPlaying = r.IsPlaying, createdAt = r.CreatedAtUtc
                        };
                    }
                }).ToList();
        }

        public void MapConnection(string connectionId, string roomCode) =>
            _connectionToRoom[connectionId] = roomCode.ToUpperInvariant();

        public bool TryPopConnection(string connectionId, out string roomCode) =>
            _connectionToRoom.TryRemove(connectionId, out roomCode!);

        public void CleanupStaleRooms()
        {
            var now = DateTime.UtcNow;
            foreach (var kv in _rooms)
            {
                lock (kv.Value.SyncLock)
                {
                    if (kv.Value.Participants.Count == 0 && (now - kv.Value.LastActivityUtc).TotalMinutes > 20)
                        _rooms.TryRemove(kv.Key, out _);
                }
            }
        }

        private string GenerateCode()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var buf = new char[6];
                for (int i = 0; i < 6; i++) buf[i] = chars[Random.Shared.Next(chars.Length)];
                string code = new string(buf);
                if (!_rooms.ContainsKey(code)) return code;
            }
            return Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        }
    }
}
