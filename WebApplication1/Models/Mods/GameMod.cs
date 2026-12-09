namespace WebApplication1.Models.Mods
{
    public class GameMod
    {
        public int Id { get; set; }
        public int AuthorUserId { get; set; }
        public string AuthorName { get; set; } = string.Empty;
        public bool IsOfficial { get; set; } = false;

        public string Title { get; set; } = string.Empty;
        public string GameName { get; set; } = string.Empty;
        public string Category { get; set; } = "Геймплей";
        public string ModVersion { get; set; } = "1.0";
        public string GameVersion { get; set; } = "Актуальна";
        public string Description { get; set; } = string.Empty;
        public string InstallGuide { get; set; } = string.Empty;
        public string SourceUrl { get; set; } = string.Empty;
        public string LicenseInfo { get; set; } = "Авторська робота / Вільне поширення";

        public decimal Price { get; set; } = 0m;
        public string CoverUrl { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; } = 0;

        public string FileSha256 { get; set; } = string.Empty;
        public string ScanStatus { get; set; } = "Clean";
        public string ScanDetails { get; set; } = "Перевірено локальним сканером";
        public DateTime? ScannedAt { get; set; }

        public int DownloadsCount { get; set; } = 0;
        public bool IsApproved { get; set; } = true;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    public class ModPurchase
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public int ModId { get; set; }
        public decimal PaidAmount { get; set; }
        public DateTime PurchasedAt { get; set; } = DateTime.Now;
    }

    public class ModReview
    {
        public int Id { get; set; }
        public int ModId { get; set; }
        public int UserId { get; set; }
        public string AuthorName { get; set; } = string.Empty;
        public int Rating { get; set; } = 5;
        public string Comment { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }
}
