using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using System.Data;
using System.IO.Compression;
using System.Text.RegularExpressions;
using WebApplication1.Data;
using WebApplication1.Hubs;
using WebApplication1.Middleware;
using WebApplication1.Options;
using WebApplication1.Services;

// Allow DateTime writes to PostgreSQL timestamp columns seamlessly
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

// Sanitize ASPNETCORE_URLS so accidental path suffixes never crash Kestrel
var rawUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (!string.IsNullOrWhiteSpace(rawUrls))
{
    var cleanUrls = rawUrls
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(u =>
        {
            if (Uri.TryCreate(u, UriKind.Absolute, out var uri))
                return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
            return u;
        })
        .Where(u => !string.IsNullOrWhiteSpace(u));

    var joined = string.Join(";", cleanUrls);
    if (!string.IsNullOrWhiteSpace(joined))
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", joined);
}

var builder = WebApplication.CreateBuilder(args);

var portStr = Environment.GetEnvironmentVariable("PORT");
int listenPort = int.TryParse(portStr, out var p) && p > 0 ? p : 8080;
if (!string.IsNullOrEmpty(portStr) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RAILWAY_ENVIRONMENT")))
{
    builder.WebHost.UseKestrel();
    builder.WebHost.UseUrls($"http://0.0.0.0:{listenPort}");
}

var storagePaths = new StoragePathsService(builder.Environment.ContentRootPath, builder.Environment.WebRootPath);

// Detect PostgreSQL if DATABASE_URL or DefaultConnection is configured; otherwise use SQLite
static string? ResolvePostgresConnectionString(IConfiguration config)
{
    string? raw = Environment.GetEnvironmentVariable("DATABASE_URL")
                  ?? Environment.GetEnvironmentVariable("DATABASE_PUBLIC_URL")
                  ?? config.GetConnectionString("DefaultConnection");

    if (string.IsNullOrWhiteSpace(raw)) return null;
    raw = raw.Trim();

    if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
        raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(raw);
        var userInfo = uri.UserInfo.Split(':', 2);
        string user = Uri.UnescapeDataString(userInfo[0]);
        string pass = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "";
        string dbName = uri.AbsolutePath.TrimStart('/');
        int port = uri.Port > 0 ? uri.Port : 5432;
        return $"Host={uri.Host};Port={port};Database={dbName};Username={user};Password={pass};SSL Mode=Prefer;Trust Server Certificate=true";
    }

    if (raw.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        return raw;

    return null;
}

string? pgConnectionString = ResolvePostgresConnectionString(builder.Configuration);
bool usePostgres = !string.IsNullOrWhiteSpace(pgConnectionString);

builder.Services.AddControllers();
builder.Services.AddSignalR(opts =>
{
    opts.KeepAliveInterval = TimeSpan.FromSeconds(15);
    opts.ClientTimeoutInterval = TimeSpan.FromSeconds(45);
    opts.MaximumReceiveMessageSize = 192 * 1024;
});
builder.Services.AddResponseCompression(opts =>
{
    opts.EnableForHttps = true;
    opts.Providers.Add<BrotliCompressionProvider>();
    opts.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton(storagePaths);
builder.Services.AddSingleton<PasswordService>();
builder.Services.AddSingleton<SessionTokenService>();
builder.Services.AddSingleton<PwnedPasswordService>();
builder.Services.AddSingleton<FeatureFlagService>();
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<BadgeService>();
builder.Services.AddSingleton<VideoResolverService>();
builder.Services.AddSingleton<R2StorageService>();
builder.Services.Configure<DdosOptions>(builder.Configuration.GetSection(DdosOptions.SectionName));
builder.Services.AddSingleton<DdosProtectionService>();
builder.Services.AddSingleton<WatchPartyStore>();
builder.Services.AddScoped<AccessControlService>();
builder.Services.AddSingleton<TelegramNotifyService>();
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<TelegramBackgroundWorker>();
    builder.Services.AddHostedService<WatchPartyCleanupWorker>();
    builder.Services.AddHostedService<DailyDatabaseBackupWorker>();
}
builder.Services.AddScoped<FileSecurityService>();

builder.Services.AddDbContext<AppDbContext>(options =>
{
    if (usePostgres)
        options.UseNpgsql(pgConnectionString!);
    else
        options.UseSqlite($"Data Source={storagePaths.DbPath};Cache=Shared");
});

// Same-origin works without CORS; optionally allow explicit origins via ALLOWED_ORIGINS env var
var allowedOrigins = (Environment.GetEnvironmentVariable("ALLOWED_ORIGINS") ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (allowedOrigins.Length > 0)
            policy.WithOrigins(allowedOrigins).AllowAnyMethod().AllowAnyHeader().AllowCredentials();
        else
            policy.SetIsOriginAllowed(_ => false);
    });
});

var app = builder.Build();

static void ExecDdl(AppDbContext db, string sql)
{
    var conn = db.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}

static void EnsureColumn(AppDbContext db, string table, string column, string sqlDef, bool isPg)
{
    if (!Regex.IsMatch(table, @"^[A-Za-z0-9_]+$") || !Regex.IsMatch(column, @"^[A-Za-z0-9_]+$"))
        throw new ArgumentException("Некоректна назва таблиці або колонки");

    if (isPg)
    {
        ExecDdl(db, $"ALTER TABLE \"{table}\" ADD COLUMN IF NOT EXISTS \"{column}\" {sqlDef};");
        return;
    }

    var conn = db.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $"PRAGMA table_info({table});";
    bool exists = false;
    using (var reader = cmd.ExecuteReader())
    {
        while (reader.Read())
        {
            if (string.Equals(reader["name"]?.ToString(), column, StringComparison.OrdinalIgnoreCase))
            {
                exists = true;
                break;
            }
        }
    }

    if (!exists)
        ExecDdl(db, $"ALTER TABLE {table} ADD COLUMN {column} {sqlDef};");
}

static void ResetCorruptedSqliteFiles(string dbPath)
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
    if (File.Exists(dbPath))
    {
        try { File.Move(dbPath, $"{dbPath}.corrupt_{stamp}", overwrite: true); }
        catch { try { File.Delete(dbPath); } catch { } }
    }
    foreach (var suffix in new[] { "-wal", "-shm" })
    {
        string sidecar = dbPath + suffix;
        if (File.Exists(sidecar))
        {
            try { File.Delete(sidecar); } catch { }
        }
    }
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (!usePostgres)
    {
        try
        {
            db.Database.EnsureCreated();
            // Quick integrity probe on existing SQLite file
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) conn.Open();
            using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "PRAGMA quick_check;";
            var checkResult = checkCmd.ExecuteScalar()?.ToString();
            if (!string.Equals(checkResult, "ok", StringComparison.OrdinalIgnoreCase))
            {
                conn.Close();
                ResetCorruptedSqliteFiles(storagePaths.DbPath);
                db.Database.EnsureCreated();
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            try { db.Database.CloseConnection(); } catch { }
            ResetCorruptedSqliteFiles(storagePaths.DbPath);
            db.Database.EnsureCreated();
        }

        // Enable WAL mode & busy timeout for reliable concurrent access on SQLite
        ExecDdl(db, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
    }
    else
    {
        db.Database.EnsureCreated();
    }

    if (usePostgres)
    {
        EnsureColumn(db, "Users", "CanAccessBuilder3D", "BOOLEAN NOT NULL DEFAULT FALSE", true);
        EnsureColumn(db, "Users", "SessionVersion", "INTEGER NOT NULL DEFAULT 1", true);
        EnsureColumn(db, "Users", "LastLoginAtUtc", "TIMESTAMP NULL", true);
        EnsureColumn(db, "AccessRules", "AllowBuilder3D", "BOOLEAN NOT NULL DEFAULT FALSE", true);
        EnsureColumn(db, "GameMods", "SourceUrl", "TEXT NOT NULL DEFAULT ''", true);
        EnsureColumn(db, "GameMods", "LicenseInfo", "TEXT NOT NULL DEFAULT ''", true);
        EnsureColumn(db, "MediaItems", "SourceLicense", "TEXT NOT NULL DEFAULT ''", true);
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""UserLoginHistories"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""UserId"" INTEGER NOT NULL,
            ""IpAddress"" TEXT NOT NULL DEFAULT '',
            ""DeviceLabel"" TEXT NOT NULL DEFAULT '',
            ""UserAgent"" TEXT NOT NULL DEFAULT '',
            ""Success"" BOOLEAN NOT NULL DEFAULT TRUE,
            ""Reason"" TEXT NOT NULL DEFAULT '',
            ""CreatedAtUtc"" TIMESTAMP NOT NULL DEFAULT NOW());");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""AuditLogs"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""ActorUserId"" INTEGER NOT NULL DEFAULT 0,
            ""ActorName"" TEXT NOT NULL DEFAULT '',
            ""Action"" TEXT NOT NULL DEFAULT '',
            ""Target"" TEXT NOT NULL DEFAULT '',
            ""Details"" TEXT NOT NULL DEFAULT '',
            ""IpAddress"" TEXT NOT NULL DEFAULT '',
            ""CreatedAt"" TIMESTAMP NOT NULL DEFAULT NOW());");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""UserActivityStats"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""UserId"" INTEGER NOT NULL,
            ""WatchRoomsJoined"" INTEGER NOT NULL DEFAULT 0,
            ""VoiceJoins"" INTEGER NOT NULL DEFAULT 0,
            ""RouletteSwipes"" INTEGER NOT NULL DEFAULT 0,
            ""MomentsSaved"" INTEGER NOT NULL DEFAULT 0,
            ""RatingsSubmitted"" INTEGER NOT NULL DEFAULT 0,
            ""UpdatedAt"" TIMESTAMP NOT NULL DEFAULT NOW());");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""MediaRoomRatings"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""MediaItemId"" INTEGER NOT NULL,
            ""UserId"" INTEGER NOT NULL,
            ""Score"" INTEGER NOT NULL DEFAULT 5,
            ""UpdatedAt"" TIMESTAMP NOT NULL DEFAULT NOW());");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""MediaAudioTracks"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""MediaItemId"" INTEGER NOT NULL,
            ""LanguageCode"" TEXT NOT NULL DEFAULT 'uk',
            ""Label"" TEXT NOT NULL DEFAULT 'Українська',
            ""TrackKind"" TEXT NOT NULL DEFAULT 'VideoDub',
            ""StreamUrl"" TEXT NOT NULL DEFAULT '',
            ""IsDefault"" BOOLEAN NOT NULL DEFAULT FALSE,
            CONSTRAINT ""FK_MediaAudioTracks_MediaItems"" FOREIGN KEY (""MediaItemId"") REFERENCES ""MediaItems"" (""Id"") ON DELETE CASCADE);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""MediaSubtitles"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""MediaItemId"" INTEGER NOT NULL,
            ""LanguageCode"" TEXT NOT NULL DEFAULT 'uk',
            ""Label"" TEXT NOT NULL DEFAULT 'Українська',
            ""VttContent"" TEXT NOT NULL DEFAULT '',
            ""IsDefault"" BOOLEAN NOT NULL DEFAULT FALSE,
            CONSTRAINT ""FK_MediaSubtitles_MediaItems"" FOREIGN KEY (""MediaItemId"") REFERENCES ""MediaItems"" (""Id"") ON DELETE CASCADE);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ""ModReviews"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""ModId"" INTEGER NOT NULL,
            ""UserId"" INTEGER NOT NULL,
            ""AuthorName"" TEXT NOT NULL DEFAULT '',
            ""Rating"" INTEGER NOT NULL DEFAULT 5,
            ""Comment"" TEXT NOT NULL DEFAULT '',
            ""CreatedAt"" TIMESTAMP NOT NULL DEFAULT NOW());");

        // Performance & security indexes (idempotent)
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_UserLoginHistories_UserId_CreatedAtUtc"" ON ""UserLoginHistories"" (""UserId"", ""CreatedAtUtc"" DESC);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_AuditLogs_CreatedAt"" ON ""AuditLogs"" (""CreatedAt"" DESC);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_WatchProgresses_UserId_MediaItemId"" ON ""WatchProgresses"" (""UserId"", ""MediaItemId"");");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_UserWatchlists_UserId_MediaItemId"" ON ""UserWatchlists"" (""UserId"", ""MediaItemId"");");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_MediaRoomRatings_MediaItemId_UserId"" ON ""MediaRoomRatings"" (""MediaItemId"", ""UserId"");");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_AccessRules_IdentifierType_Identifier"" ON ""AccessRules"" (""IdentifierType"", ""Identifier"");");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_Users_Email"" ON ""Users"" (""Email"");");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS ""IX_Users_Phone"" ON ""Users"" (""Phone"");");
    }
    else
    {
        EnsureColumn(db, "Users", "CanAccessBuilder3D", "INTEGER NOT NULL DEFAULT 0", false);
        EnsureColumn(db, "Users", "SessionVersion", "INTEGER NOT NULL DEFAULT 1", false);
        EnsureColumn(db, "Users", "LastLoginAtUtc", "TEXT NULL", false);
        EnsureColumn(db, "AccessRules", "AllowBuilder3D", "INTEGER NOT NULL DEFAULT 0", false);
        EnsureColumn(db, "GameMods", "SourceUrl", "TEXT NOT NULL DEFAULT ''", false);
        EnsureColumn(db, "GameMods", "LicenseInfo", "TEXT NOT NULL DEFAULT ''", false);
        EnsureColumn(db, "MediaItems", "SourceLicense", "TEXT NOT NULL DEFAULT ''", false);
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS UserLoginHistories (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            UserId INTEGER NOT NULL,
            IpAddress TEXT NOT NULL DEFAULT '',
            DeviceLabel TEXT NOT NULL DEFAULT '',
            UserAgent TEXT NOT NULL DEFAULT '',
            Success INTEGER NOT NULL DEFAULT 1,
            Reason TEXT NOT NULL DEFAULT '',
            CreatedAtUtc TEXT NOT NULL);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS AuditLogs (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ActorUserId INTEGER NOT NULL DEFAULT 0,
            ActorName TEXT NOT NULL DEFAULT '',
            Action TEXT NOT NULL DEFAULT '',
            Target TEXT NOT NULL DEFAULT '',
            Details TEXT NOT NULL DEFAULT '',
            IpAddress TEXT NOT NULL DEFAULT '',
            CreatedAt TEXT NOT NULL);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS UserActivityStats (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            UserId INTEGER NOT NULL,
            WatchRoomsJoined INTEGER NOT NULL DEFAULT 0,
            VoiceJoins INTEGER NOT NULL DEFAULT 0,
            RouletteSwipes INTEGER NOT NULL DEFAULT 0,
            MomentsSaved INTEGER NOT NULL DEFAULT 0,
            RatingsSubmitted INTEGER NOT NULL DEFAULT 0,
            UpdatedAt TEXT NOT NULL);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS MediaRoomRatings (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            MediaItemId INTEGER NOT NULL,
            UserId INTEGER NOT NULL,
            Score INTEGER NOT NULL DEFAULT 5,
            UpdatedAt TEXT NOT NULL);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS MediaAudioTracks (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            MediaItemId INTEGER NOT NULL,
            LanguageCode TEXT NOT NULL DEFAULT 'uk',
            Label TEXT NOT NULL DEFAULT 'Українська',
            TrackKind TEXT NOT NULL DEFAULT 'VideoDub',
            StreamUrl TEXT NOT NULL DEFAULT '',
            IsDefault INTEGER NOT NULL DEFAULT 0,
            CONSTRAINT FK_MediaAudioTracks_MediaItems FOREIGN KEY (MediaItemId) REFERENCES MediaItems (Id) ON DELETE CASCADE);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS MediaSubtitles (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            MediaItemId INTEGER NOT NULL,
            LanguageCode TEXT NOT NULL DEFAULT 'uk',
            Label TEXT NOT NULL DEFAULT 'Українська',
            VttContent TEXT NOT NULL DEFAULT '',
            IsDefault INTEGER NOT NULL DEFAULT 0,
            CONSTRAINT FK_MediaSubtitles_MediaItems FOREIGN KEY (MediaItemId) REFERENCES MediaItems (Id) ON DELETE CASCADE);");
        ExecDdl(db, @"CREATE TABLE IF NOT EXISTS ModReviews (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ModId INTEGER NOT NULL,
            UserId INTEGER NOT NULL,
            AuthorName TEXT NOT NULL DEFAULT '',
            Rating INTEGER NOT NULL DEFAULT 5,
            Comment TEXT NOT NULL DEFAULT '',
            CreatedAt TEXT NOT NULL);");

        // Performance & security indexes (idempotent)
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_UserLoginHistories_UserId_CreatedAtUtc ON UserLoginHistories (UserId, CreatedAtUtc DESC);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_AuditLogs_CreatedAt ON AuditLogs (CreatedAt DESC);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_WatchProgresses_UserId_MediaItemId ON WatchProgresses (UserId, MediaItemId);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_UserWatchlists_UserId_MediaItemId ON UserWatchlists (UserId, MediaItemId);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_MediaRoomRatings_MediaItemId_UserId ON MediaRoomRatings (MediaItemId, UserId);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_AccessRules_IdentifierType_Identifier ON AccessRules (IdentifierType, Identifier);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_Users_Email ON Users (Email);");
        ExecDdl(db, @"CREATE INDEX IF NOT EXISTS IX_Users_Phone ON Users (Phone);");
    }

    var owner = db.Users.FirstOrDefault(u => u.Role == "Owner");
    if (owner != null && !owner.CanAccessBuilder3D)
    {
        owner.CanAccessBuilder3D = true;
    }

    // Sync Terasa Hub roadmap milestones
    foreach (var t in db.ProjectTasks.Where(x => !x.IsCompleted && (x.Title.Contains("Голосування за наступний фільм") || x.Title.Contains("PWA"))))
    {
        t.IsCompleted = true;
    }

    var futurePlans = new (string Title, string Stage, string Priority, bool Done)[]
    {
        ("Watch Together: синхронізація YouTube/MP4/HLS, WebRTC голос, черга відео, рулетка та спільні курсори", "Виконано", "Важливо", true),
        ("Безпека платформи: HttpOnly підписані куки, HIBP-перевірка паролів, Idempotency-Key, AuditLog, авто-бекап БД", "Виконано", "Важливо", true),
        ("Відокремлення Terasa Hub та відкритий гостьовий режим без обов'язкової реєстрації", "Виконано", "Важливо", true),
        ("Підключення безкоштовного TURN-сервера (Metered/Cloudflare) для голосу за жорстким NAT", "Майбутнє: Watch Together", "Важливо", false),
        ("Хмарне відеосховище Cloudflare R2 для великих фільмів у HLS", "Майбутнє: Кінозал", "Важливо", false),
        ("Автопошук і завантаження субтитрів (OpenSubtitles) прямо у плеєр", "Майбутнє: Watch Together", "Середній", false),
        ("Галерея скріншотів, журнал змін та оновлення версії мода без видалення", "Майбутнє: Моди", "Середній", false),
        ("Відновлення пароля через SMTP та власний домен через Cloudflare", "Майбутнє: Платформа", "Середній", false)
    };

    var existingTitles = db.ProjectTasks.AsNoTracking().Select(t => t.Title).ToHashSet();
    foreach (var (title, stage, prio, done) in futurePlans)
    {
        if (!existingTitles.Contains(title))
        {
            db.ProjectTasks.Add(new WebApplication1.Models.ProjectTask
            {
                Title = title,
                Stage = stage,
                Priority = prio,
                IsCompleted = done,
                CreatedAt = DateTime.UtcNow
            });
        }
    }

    db.SaveChanges();

    var tokenSvc = scope.ServiceProvider.GetRequiredService<SessionTokenService>();
    tokenSvc.InitializePersistentKey(db);
}

var forwardedOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
#pragma warning disable ASPDEPR005
forwardedOptions.KnownNetworks.Clear();
#pragma warning restore ASPDEPR005
forwardedOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedOptions);

app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/hubs"), branch => branch.UseResponseCompression());
app.UseWebSockets();
app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseMiddleware<DdosProtectionMiddleware>();
app.UseMiddleware<IdempotencyMiddleware>();

bool runningInCloudProxy = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RAILWAY_ENVIRONMENT"))
                           || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PORT"));
if (!runningInCloudProxy && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}

app.UseMiddleware<OpenGraphMiddleware>();

var defaultFiles = new DefaultFilesOptions();
defaultFiles.DefaultFileNames.Clear();
defaultFiles.DefaultFileNames.Add("menu.html");
app.UseDefaultFiles(defaultFiles);

// Server-side RBAC protection for /admin.html: never serve admin markup to unauthenticated/non-admin callers
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.Equals("/admin.html", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.Headers["Cache-Control"] = "no-store";
        var db = ctx.RequestServices.GetRequiredService<AppDbContext>();
        var access = ctx.RequestServices.GetRequiredService<AccessControlService>();
        if (!await access.IsCallerAdminAsync(db, ctx.Request))
        {
            ctx.Response.Redirect("/login.html?next=admin.html");
            return;
        }
    }
    await next();
});

// Isolate uploaded mod archives: force downloads strictly through /api/mods/{id}/download
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/uploads/mods", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync("Direct access to mod archives is disabled. Use /api/mods/{id}/download.");
        return;
    }
    await next();
});

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(storagePaths.UploadsRoot),
    RequestPath = "/uploads",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "public,max-age=604800";
        ctx.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self'; media-src 'self'; style-src 'none'; script-src 'none'; sandbox";
    }
});
app.UseStaticFiles();

app.UseCors();
app.UseAuthorization();

app.MapGet("/health", async (AppDbContext db, StoragePathsService paths, R2StorageService r2, CancellationToken ct) =>
{
    bool dbOk = await db.Database.CanConnectAsync(ct);
    if (!dbOk)
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

    var r2Cfg = await r2.ResolveConfigAsync(db, ct);
    return Results.Ok(new
    {
        status = "Healthy",
        app = "Terasa Hub",
        database = usePostgres ? "PostgreSQL" : "SQLite",
        persistentVolume = paths.IsPersistentCloudVolume,
        r2Storage = r2Cfg.IsConfigured ? (r2Cfg.FromEnvironment ? "Cloudflare R2 (env)" : "Cloudflare R2 (admin)") : "Local",
        timestampUtc = DateTime.UtcNow
    });
});

app.MapGet("/api/features", async (AppDbContext db, FeatureFlagService features) =>
{
    var all = await features.GetAllAsync(db);
    return Results.Ok(all);
});

app.MapGet("/", () => Results.Redirect("/menu.html"));
app.MapControllers();
app.MapHub<WatchPartyHub>("/hubs/watchparty");
app.Run();

public partial class Program { }
