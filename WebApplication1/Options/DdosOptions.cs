namespace WebApplication1.Options
{
    public class DdosOptions
    {
        public const string SectionName = "Ddos";

        public bool Enabled { get; set; } = true;
        public bool ProtectLocalhostFromBan { get; set; } = true;
        public int MaxGeneralPerMinute { get; set; } = 150;
        public int MaxAuthPerMinute { get; set; } = 15;
        public int MaxUploadPerMinute { get; set; } = 15;
        public int FloodBanThresholdPerMinute { get; set; } = 260;
        public int AutoBanMinutes { get; set; } = 10;
    }
}
