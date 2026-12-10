namespace WebApplication1.Services
{
    public class StoragePathsService
    {
        public string ContentRoot { get; }
        public string WebRoot { get; }
        public string? PersistentDataDir { get; }
        public bool IsPersistentCloudVolume => !string.IsNullOrEmpty(PersistentDataDir);
        public string DbPath { get; }
        public string UploadsRoot { get; }

        public StoragePathsService(string contentRoot, string? webRoot)
        {
            ContentRoot = contentRoot;
            WebRoot = string.IsNullOrWhiteSpace(webRoot) ? Path.Combine(contentRoot, "wwwroot") : webRoot;

            // Detect persistent volume on Railway or Docker (/data)
            string? envDataDir = Environment.GetEnvironmentVariable("TERASA_DATA_DIR")
                                 ?? Environment.GetEnvironmentVariable("RAILWAY_VOLUME_MOUNT_PATH");

            if (string.IsNullOrWhiteSpace(envDataDir) && OperatingSystem.IsLinux() && Directory.Exists("/data"))
            {
                envDataDir = "/data";
            }

            if (!string.IsNullOrWhiteSpace(envDataDir))
            {
                PersistentDataDir = envDataDir.Trim();
                Directory.CreateDirectory(PersistentDataDir);
            }

            // Resolve SQLite database path
            string? explicitDb = Environment.GetEnvironmentVariable("SQLITE_PATH");
            if (!string.IsNullOrWhiteSpace(explicitDb))
            {
                DbPath = explicitDb.Trim();
            }
            else if (PersistentDataDir != null)
            {
                DbPath = Path.Combine(PersistentDataDir, "users.db");
            }
            else
            {
                DbPath = Path.Combine(ContentRoot, "users.db");
            }

            string? dbDir = Path.GetDirectoryName(DbPath);
            if (!string.IsNullOrEmpty(dbDir)) Directory.CreateDirectory(dbDir);

            // On first cloud boot with an empty Volume, copy the initial bundled users.db
            string bundledDb = Path.Combine(ContentRoot, "users.db");
            if (!File.Exists(DbPath) && File.Exists(bundledDb) &&
                !string.Equals(Path.GetFullPath(DbPath), Path.GetFullPath(bundledDb), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(bundledDb, DbPath, overwrite: false);
            }

            // Resolve persistent uploads directory (Terasa Hub folders only)
            UploadsRoot = PersistentDataDir != null
                ? Path.Combine(PersistentDataDir, "uploads")
                : Path.Combine(WebRoot, "uploads");

            Directory.CreateDirectory(UploadsRoot);
            foreach (var sub in new[] { "mods", "videos", "audio", "subtitles" })
            {
                Directory.CreateDirectory(Path.Combine(UploadsRoot, sub));
            }
        }

        public string GetUploadsSubDir(string subFolder = "")
        {
            string dir = string.IsNullOrWhiteSpace(subFolder)
                ? UploadsRoot
                : Path.Combine(UploadsRoot, subFolder);
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static bool IsInsideDirectory(string candidatePath, string rootDir)
        {
            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                              + Path.DirectorySeparatorChar;
            string fullCandidate = Path.GetFullPath(candidatePath);
            return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }

        public string? ResolvePublicUploadPath(string? publicUrl)
        {
            if (string.IsNullOrWhiteSpace(publicUrl)) return null;
            string clean = publicUrl.Trim();
            if (!clean.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase))
                return null;

            string rel = clean["/uploads/".Length..].TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(rel) || rel.Contains(".."))
                return null;

            string primary = Path.GetFullPath(Path.Combine(UploadsRoot, rel));
            if (!IsInsideDirectory(primary, UploadsRoot))
                return null;
            if (File.Exists(primary)) return primary;

            // Fallback to wwwroot/uploads if file was bundled in repo
            string webUploads = Path.Combine(WebRoot, "uploads");
            string fallback = Path.GetFullPath(Path.Combine(webUploads, rel));
            if (IsInsideDirectory(fallback, webUploads) && File.Exists(fallback))
                return fallback;

            return primary;
        }
    }
}
