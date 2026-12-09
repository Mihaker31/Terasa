namespace WebApplication1.Models.Cinema
{
    public class MediaItem
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string OriginalTitle { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Фільм";
        public string Genre { get; set; } = "Драма";
        public int ReleaseYear { get; set; } = 2024;
        public double Rating { get; set; } = 8.0;
        public string Duration { get; set; } = "2 год";
        public string Description { get; set; } = string.Empty;
        public string PosterUrl { get; set; } = string.Empty;
        public string StreamUrl { get; set; } = string.Empty;
        public int EpisodesCount { get; set; } = 1;
        public bool IsFeatured { get; set; } = false;
        public string SourceLicense { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        public List<MediaAudioTrack> AudioTracks { get; set; } = new();
        public List<MediaSubtitle> Subtitles { get; set; } = new();
    }

    public class MediaAudioTrack
    {
        public int Id { get; set; }
        public int MediaItemId { get; set; }
        public string LanguageCode { get; set; } = "uk";
        public string Label { get; set; } = "Українська";
        public string TrackKind { get; set; } = "VideoDub"; // VideoDub (alternate video stream) | ExternalAudio (synced mp3/m4a/ogg)
        public string StreamUrl { get; set; } = string.Empty;
        public bool IsDefault { get; set; } = false;

        public MediaItem? MediaItem { get; set; }
    }

    public class MediaSubtitle
    {
        public int Id { get; set; }
        public int MediaItemId { get; set; }
        public string LanguageCode { get; set; } = "uk";
        public string Label { get; set; } = "Українська";
        public string VttContent { get; set; } = string.Empty;
        public bool IsDefault { get; set; } = false;

        public MediaItem? MediaItem { get; set; }
    }

    public class UserWatchlist
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public int MediaItemId { get; set; }
        public DateTime AddedAt { get; set; } = DateTime.Now;
    }

    public class WatchProgress
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public int MediaItemId { get; set; }
        public int EpisodeNumber { get; set; } = 1;
        public double PositionSeconds { get; set; } = 0;
        public double DurationSeconds { get; set; } = 0;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }
}
