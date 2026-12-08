using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using System.Data;
using System.Text.RegularExpressions;
using WebApplication1.Data;
using WebApplication1.Hubs;
using WebApplication1.Middleware;
using WebApplication1.Options;
using WebApplication1.Services;

// Allow DateTime.Now (Local) writes to PostgreSQL timestamp columns seamlessly
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

// Sanitize ASPNETCORE_URLS so any accidental path suffix never crashes Kestrel
var rawUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (!string.IsNullOrWhiteSpace(rawUrls))
{
    var cleanUrls = rawUrls
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(u =>
        {
            if (Uri.TryCreate(u, UriKind.Absolute, out var uri))
                return $"{uri.Scheme}://{uri.Host}:{(uri.IsDefaultPort ? 8080 : uri.Port)}";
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
        options.UseSqlite($"Data Source={storagePaths.DbPath}");
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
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
    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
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
    }
    else
    {
        db.Database.EnsureCreated();
    }

    if (usePostgres)
    {
        EnsureColumn(db, "Users", "CanAccessBuilder3D", "BOOLEAN NOT NULL DEFAULT FALSE", true);
        EnsureColumn(db, "AccessRules", "AllowBuilder3D", "BOOLEAN NOT NULL DEFAULT FALSE", true);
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
    }
    else
    {
        EnsureColumn(db, "Users", "CanAccessBuilder3D", "INTEGER NOT NULL DEFAULT 0", false);
        EnsureColumn(db, "AccessRules", "AllowBuilder3D", "INTEGER NOT NULL DEFAULT 0", false);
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
    }

    var owner = db.Users.FirstOrDefault(u => u.Role == "Owner");
    if (owner != null && !owner.CanAccessBuilder3D)
    {
        owner.CanAccessBuilder3D = true;
    }

    // Sync roadmap milestones (works on both SQLite and Railway PostgreSQL)
    var completedNow = new[]
    {
        "Голосування за наступний фільм у кімнаті «Разом» та швидке перемикання серій",
        "Власний домен через Cloudflare + PWA (встановлення сайту на телефон як додатку)"
    };
    foreach (var t in db.ProjectTasks.Where(x => !x.IsCompleted && (x.Title.Contains("Голосування за наступний фільм") || x.Title.Contains("фото-референс") || x.Title.Contains("PWA"))))
    {
        t.IsCompleted = true;
    }

    var futurePlans = new (string Title, string Stage, string Priority, bool Done)[]
    {
        ("Повноцінні налаштування сайту (тема, вибір мікрофона, мова Watch Together, зміна пароля, контакти кондитера)", "Виконано у v14", "Важливо", true),
        ("Портфоліо тортів без цін + замовлення свого торта з фото-референсом у кондитера", "Виконано у v14", "Важливо", true),
        ("Голосування за наступний фільм у черзі Watch Together + Low-Latency WebRTC голос", "Виконано у v14", "Важливо", true),
        ("PWA-режим (встановлення Terasa на телефон як окремий додаток)", "Виконано у v14", "Важливо", true),
        ("Сліпа рулетка (Movie Tinder), Auto-Ducking при розмові та кіно-моменти з PNG-підсумком у Watch Together", "Виконано у v15", "Важливо", true),
        ("AR-примірка 3D-торта на реальному столі через камеру телефону (WebXR / Quick Look / .glb)", "Виконано у v15", "Важливо", true),
        ("Інтерактивна дегустаційна карта смаків для підбору начинки в портфоліо тортів", "Виконано у v15", "Важливо", true),
        ("Повний аудит і полірування v16: Npgsql DateTime fix, безпечний фон Telegram, Path Traversal, auth write-запитів, dark mode", "Виконано у v16", "Важливо", true),
        ("Архітектура v17: xUnit Unit/Integration тести, GitHub Actions CI, Docker Compose, Channel-черга, /health, модульний watch.html", "Виконано у v17", "Важливо", true),
        ("Безпека й експлуатація v18: HttpOnly підписані куки, HIBP-перевірка паролів, Idempotency-Key, AuditLog, Feature Flags, CSP, авто-бекап БД у Telegram", "Виконано у v18", "Важливо", true),
        ("UX-прорив v19: Document PiP у Watch Together, Command Palette (Ctrl+K), Native View Transitions, Skeleton + Optimistic UI, динамічні OG-прев'ю для Telegram", "Виконано у v19", "Важливо", true),
        ("Залучення і менеджмент v20: система бейджів, живий онлайн-індикатор кімнат, 4-кроковий квіз торта, Канбан-дошка заявок + SLA-нагадування в Telegram, «Вечірні колекції»", "Виконано у v20", "Важливо", true),
        ("Підключення безкоштовного TURN-сервера (Metered/Cloudflare) для голосу за жорстким NAT", "Майбутнє: Кіно та Watch Together", "Важливо", false),
        ("Хмарне відеосховище Cloudflare R2 для великих фільмів у HLS", "Майбутнє: Кіно та Watch Together", "Важливо", false),
        ("Автопошук і завантаження субтитрів (OpenSubtitles) прямо у плеєр", "Майбутнє: Кіно та Watch Together", "Середній", false),
        ("Спільна дошка ідей / колаж для клієнта перед замовленням торта + PDF-техкарта з 3D-студії", "Майбутнє: Торти та 3D", "Середній", false),
        ("Бібліотека 3D-декору: фігурки, живі квіти, топери з власним текстом", "Майбутнє: Торти та 3D", "Згодом", false),
        ("Галерея скріншотів, журнал змін (changelog) та оновлення версії мода без видалення", "Майбутнє: Моди і спільнота", "Середній", false),
        ("Відновлення пароля через SMTP та власний домен через Cloudflare", "Майбутнє: Платформа та безпека", "Середній", false)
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
                CreatedAt = DateTime.Now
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

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(storagePaths.UploadsRoot),
    RequestPath = "/uploads",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "public,max-age=604800";
    }
});
app.UseStaticFiles();

app.UseCors();
app.UseAuthorization();
app.MapGet("/health", async (AppDbContext db, StoragePathsService paths) =>
{
    bool dbOk = await db.Database.CanConnectAsync();
    return dbOk
        ? Results.Ok(new
        {
            status = "Healthy",
            database = usePostgres ? "PostgreSQL" : "SQLite",
            persistentVolume = paths.IsPersistentCloudVolume,
            timestampUtc = DateTime.UtcNow
        })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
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
