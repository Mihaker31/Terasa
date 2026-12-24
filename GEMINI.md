# GEMINI.md — Terasa Hub

Цей файл описує архітектуру, структуру та обов'язкові правила розробки проєкту **Terasa Hub** для локального AI-агента. Дотримуйся цих правил при будь-яких змінах у коді.

---

## 1. Огляд проєкту та стек

**Terasa Hub** — веб-платформа для спільного перегляду відео (Watch Together) із голосовим P2P-чатом, каталогом Кінозалу та каталогом ігрових модів.

* **Backend:** C# / ASP.NET Core 10 (`net10.0`), Entity Framework Core 10, SignalR (`/hubs/watchparty`).
* **БД:** SQLite (локально, режим WAL + `busy_timeout=5000`, `Cache=Shared`) або PostgreSQL (Railway через `DATABASE_URL`).
* **Frontend:** Чистий HTML5, CSS3, Vanilla JS у `WebApplication1/wwwroot/` (без npm/webpack/React-збірки).
* **Зовнішні клієнтські бібліотеки (CDN):** `@microsoft/signalr`, `hls.js`, YouTube IFrame API.
* **Хостинг:** Docker / Railway (з опціональним постійним Volume `/data`).
node -v
> **Важливо:** Terasa Hub повністю відокремлений від проєкту CakeMe. Не додавай і не повертай файли кондитерської (`calc.html`, `map.html`, `CalcController`, `MarketController`, `CakeProjectsController`, папки `cakes3d`/`refs`).

---

## 2. Структура проєкту (`WebApplication1/`)

* **`Program.cs`** — точка входу, DI-контейнер, ініціалізація БД та WAL, CORS, `UseForwardedHeaders`, серверний захист `/admin.html`, ізоляція `/uploads/mods`, `/health`, `/api/features`, мапінг `WatchPartyHub`.
* **`Controllers/` (8 активних контролерів):**
  * `WatchPartyController.cs` — створення/список кімнат, `/presence`, `/ice-config`, `/resolve-url`, `/clean-hls`, кіно-бінго та емоції.
  * `CinemaController.cs` — каталог фільмів, аудіодоріжки, WebVTT-субтитри, прогрес перегляду, watchlist, TMDB-імпорт, завантаження медіа.
  * `ModsController.cs` — каталог модів, завантаження з перевіркою безпеки, карантин модерації, відгуки, скарги, ізольоване завантаження.
  * `AdminController.cs` — користувачі, ролі, правила доступу, DDoS/IP-бани, Telegram, TURN, Feature Flags, Audit Log, бекап БД.
  * `AuthController.cs` — реєстрація, вхід, вихід, профіль, зміна пароля, перевірка HIBP.
  * `SearchController.cs` — глобальний пошук для Command Palette (`Ctrl+K`) по фільмах, модах і кімнатах.
  * `TasksController.cs` — дорожня карта розвитку проєкту.
  * `DiagnosticsController.cs` — прийом JS-помилок із браузера (з rate-limit та дедуплікацією).
* **`Hubs/WatchPartyHub.cs`** — real-time синхронізація плеєра, чат, реакції, WebRTC-сигналінг голосу, черга, Movie Tinder (рулетка), моменти, оцінки, опитування, лазерні курсори та малювання.
* **`Services/`:**
  * `WatchPartyStore.cs` — in-memory сховище кімнат, учасників, чату, черги, рулетки, моментів, бінго та теплової карти емоцій.
  * `VideoResolverService.cs` — SSRF-захищений розбір URL (YouTube, MP4, HLS, embed) та очищення `.m3u8` від реклами.
  * `AccessControlService.cs` + `SessionTokenService.cs` + `PasswordService.cs` + `PwnedPasswordService.cs` — автентифікація, ролі, PBKDF2, HMAC-SHA256 куки.
  * `FileSecurityService.cs` — перевірка magic bytes, глибока інспекція ZIP (Zip Slip / Zip Bomb / виконувані файли), SHA-256, опціональний VirusTotal.
  * `DdosProtectionService.cs`, `FeatureFlagService.cs`, `AuditLogService.cs`, `BadgeService.cs`, `StoragePathsService.cs`, `TelegramNotifyService.cs`, `DailyDatabaseBackupWorker.cs`.
* **`Middleware/`:** `GlobalExceptionMiddleware.cs`, `DdosProtectionMiddleware.cs`, `IdempotencyMiddleware.cs`, `OpenGraphMiddleware.cs`.
* **`wwwroot/`:**
  * Сторінки: `menu.html` (головна), `watch.html`, `cinema.html`, `mods.html`, `login.html`, `settings.html`, `admin.html`, `tasks.html`.
  * Спільні скрипти та стилі: `app.js`, `style.css`, `sw.js`, `js/command-palette.js`.
  * Модулі Watch Together: `js/watch-voice.js` (WebRTC P2P + просторовий звук), `js/watch-features.js` (авто-приглушення, рулетка, моменти, бінго, Ambilight, кіноквиток), `js/watch-cursors.js` (курсори, лазер, опитування, PiP).

---

## 3. Обов'язкові правила безпеки (Non-Negotiable)

1. **Авторизація тільки через підписану cookie:**
   * Завжди визначай користувача через `AccessControlService.ResolveCallerAsync(_context, Request)`.
   * **НІКОЛИ** не довіряй заголовку `X-User-Id` або параметру `?userId=` у query-string для авторизації чи доступу до приватних даних (захист від IDOR та підміни акаунта).
2. **Захист від SSRF:**
   * Будь-які серверні HTTP-запити до зовнішніх URL користувача мають проходити виключно через `VideoResolverService` (`IsSafePublicHttpUri` + `SocketsHttpHandler.ConnectCallback` із перевіркою публічних IPv4/IPv6 + ручна перевірка редиректів + ліміт розміру тіла).
3. **Секрети та адмінка:**
   * Прямий доступ до `/admin.html` захищений на сервері в `Program.cs` (редирект на `/login.html` для не-адмінів).
   * Ніколи не повертай у відповідях API сирі секрети (`TelegramBotToken`, `VirusTotalApiKey`, `TmdbApiKey`, `TurnUsername`, `TurnCredential`, `SessionSigningKey`) та не повертай клієнту сирий `ex.Message` від `HttpClient` (може містити токен у URL).
   * Усі критичні адмін-дії логуй через `AuditLogService.RecordAsync(...)`.
4. **Безпека файлів та модів:**
   * Прямий доступ до `/uploads/mods/*` заборонений (`403`) — завантаження лише через `GET /api/mods/{id}/download`.
   * Нові моди від звичайних користувачів проходять `FileSecurityService` і отримують `IsApproved = false` до схвалення адміном.
   * При видаленні сутностей (`MediaItem`, `GameMod` тощо) прибирай невикористовувані файли з диска.
5. **Потокобезпека у `WatchPartyStore`:**
   * Будь-яке читання, сортування чи зміна колекцій усередині `WatchRoom` (`Participants`, `Chat`, `Queue`, `RouletteCandidates`, `Moments`, `Ratings`) виконується **виключно** всередині `lock (room.SyncLock)`.
6. **IP та Rate Limiting:**
   * Для визначення IP клієнта використовуй `HttpContext.Connection.RemoteIpAddress` (вже оброблений `UseForwardedHeaders`), а не сирий заголовок `X-Forwarded-For`.

---

## 4. Правила для Frontend і SQL

* **SQL-запити:** фільтрацію, сортування та пагінацію (`Skip`/`Take`) виконуй у SQL до завантаження в пам'ять. Не підвантажуй важкі поля (наприклад, `MediaSubtitles.VttContent`) у спискових запитах — використовуй `.Select(...)` проєкцію.
* **Час:** у БД зберігай `DateTime.UtcNow`. Для відображення локального часу в чаті/моментах використовуй `WatchTimeHelper.CurrentKyivHHmm()` (`Europe/Kyiv`).
* **Кеш браузера (`sw.js`):** після змін у `style.css`, `app.js` або `wwwroot/js/*` піднімай версію `CACHE_NAME` у `wwwroot/sw.js`.
* **Чистота `wwwroot/`:** не створюй у `wwwroot/` службових файлів IDE (`jsconfig.json`, `*.d.ts`), оскільки ця папка публічно роздається веб-сервером.
* **Мова інтерфейсу:** українська (у `watch.html` додатково підтримується перемикач UA/EN).

---

## 5. Перевірка змін

Після внесення змін у C#-код обов'язково перевіряй збірку командою:
```powershell
dotnet build WebApplication1/WebApplication1.csproj
```
Для JS/HTML-файлів перевіряй відсутність синтаксичних помилок і синхронність усіх API-маршрутів із відповідними контролерами та `WatchPartyHub.cs`.