using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.AspNetCore;
using Serilog;
using Serilog.Filters;
using System.Security.Claims;
using System.Data;
using System.Threading.RateLimiting;
using VentaMap.Data;
using VentaMap.Models;
using VentaMap.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((context, _, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        path: context.Configuration["Logging:File:Path"] ?? "/var/log/ventamap/web-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: context.Configuration.GetValue<int?>("Logging:File:RetainedFileCountLimit") ?? 90,
        shared: true)
    .WriteTo.Logger(videoUploadLog => videoUploadLog
        .Filter.ByIncludingOnly(Matching.FromSource<VideoUploadLog>())
        .WriteTo.File(
            path: context.Configuration["Logging:VideoUploadFile:Path"] ?? "/var/log/ventamap/video-upload-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: context.Configuration.GetValue<int?>("Logging:VideoUploadFile:RetainedFileCountLimit") ?? 90,
            shared: true)));
var applyMigrationsOnStartup = GetBooleanSetting(builder.Configuration, "Database:ApplyMigrationsOnStartup");
var runSeedDataOnStartup = GetBooleanSetting(builder.Configuration, "Database:RunSeedDataOnStartup");
var configuredUrls = builder.Configuration["urls"]
    ?? builder.Configuration["ASPNETCORE_URLS"]
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
    ?? string.Empty;
var hasHttpsUrlConfigured = configuredUrls
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Any(url => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
var sharedApplicationName = builder.Configuration["Authentication:SharedApplicationName"] ?? "VentaMap";
var maxUploadRequestBytes = builder.Configuration.GetValue<long?>("Uploads:MaxRequestBodyBytes") ?? 160L * 1024 * 1024;

builder.Services.AddRazorPages(options =>
{
    // URL pública y legible para compartir anuncios. La ruta histórica sigue
    // disponible para no invalidar enlaces ya enviados.
    options.Conventions.AddPageRoute("/Publications/Details", "/anuncio/{id:int}");
});
builder.Services.AddControllersWithViews();
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients)
    .WithTools<McpListingTools>();
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("mcp-public", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxUploadRequestBytes;
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxUploadRequestBytes;
});
builder.Services.AddDbContext<VentaMapDbContext>(options =>
{
    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString));
});

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = builder.Configuration["Authentication:CookieName"] ?? ".VentaMap.Auth.v2";
        options.Cookie.Domain = builder.Configuration["Authentication:CookieDomain"];
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
    });

var googleClientId = builder.Configuration["Authentication:Google:ClientId"];
var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"];
if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret))
{
    builder.Services.AddAuthentication()
        .AddGoogle(options =>
        {
            options.ClientId = googleClientId;
            options.ClientSecret = googleClientSecret;
            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.Events.OnTicketReceived = async context =>
            {
                var db = context.HttpContext.RequestServices.GetRequiredService<VentaMapDbContext>();
                var email = context.Principal?.FindFirstValue(ClaimTypes.Email);
                if (string.IsNullOrWhiteSpace(email))
                {
                    return;
                }

                var name = context.Principal?.Identity?.Name
                    ?? context.Principal?.FindFirstValue(ClaimTypes.Name)
                    ?? email;

                var user = await db.Users.FirstOrDefaultAsync(x => x.Email == email.ToLower());
                if (user is null)
                {
                    user = new ApplicationUser
                    {
                        Name = name,
                        Email = email.ToLower(),
                        Phone = string.Empty,
                        RespondsEmails = false,
                        AcceptsCalls = true,
                        RespondsWhatsApp = true,
                        ContactPreference = "Calls|WhatsApp",
                        PasswordHash = string.Empty,
                        AuthProvider = "Google"
                    };
                    db.Users.Add(user);
                    await db.SaveChangesAsync();
                }

                var claims = new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new(ClaimTypes.Name, user.Name),
                    new(ClaimTypes.Email, user.Email),
                    new("phone", user.Phone ?? string.Empty),
                    new("contact-preference", BuildContactPreference(user.RespondsEmails, user.AcceptsCalls, user.RespondsWhatsApp)),
                    new("provider", user.AuthProvider),
                    new("is-admin", user.IsAdmin ? "true" : "false"),
                    new("is-debug", user.IsDebugUser ? "true" : "false")
                };

                context.Principal = new ClaimsPrincipal(
                    new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                if (context.Properties is not null)
                {
                    context.Properties.IsPersistent = true;
                }

                context.Response.Cookies.Delete(NavigationLocalityService.CookieName);
                context.Response.Cookies.Delete(PublicationGroupPreferenceService.CookieName);
            };
        });
}

builder.Services.AddHttpContextAccessor();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});
var dataProtectionBuilder = builder.Services.AddDataProtection()
    .SetApplicationName(sharedApplicationName);
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    dataProtectionBuilder.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}
builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<CloudflareR2ImageStorageService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<PublicationService>();
builder.Services.AddSingleton<ExchangeRateService>();
builder.Services.AddHostedService<ExchangeRateWorker>();
builder.Services.AddScoped<McpListingTools>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<McpDailyQueryLimitService>();
builder.Services.AddScoped<BillingService>();
builder.Services.AddScoped<PricingService>();
builder.Services.AddHttpClient<MercadoPagoService>();
builder.Services.AddHttpClient<MetaConversionsService>();
builder.Services.AddScoped<PublicationAnalyticsService>();
builder.Services.AddScoped<SiteAnalyticsService>();
builder.Services.AddScoped<SiteExperienceAnalyticsService>();
builder.Services.AddSingleton<SiteVisitQueue>();
builder.Services.AddHostedService<SiteVisitBackgroundService>();
builder.Services.AddScoped<PublicationGroupTypeService>();
builder.Services.AddScoped<PublicationCategoryService>();
builder.Services.AddScoped<PublicationCategoryFieldService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<FavoriteService>();
builder.Services.AddScoped<PriceAlertService>();
builder.Services.AddScoped<SharedPublicationListService>();
builder.Services.AddScoped<SuggestionService>();
builder.Services.AddScoped<VentaMapParameterService>();
builder.Services.AddScoped<GeminiExpressPublicationService>();
builder.Services.AddHttpClient("gemini-express", client => client.Timeout = TimeSpan.FromSeconds(45));
builder.Services.AddScoped<ReviewService>();
builder.Services.AddScoped<CurrentUserAccessor>();
builder.Services.AddScoped<NavigationLocalityService>();
builder.Services.AddScoped<PublicationGroupPreferenceService>();
builder.Services.AddHttpClient<ArgentineLocalityLookupService>();
builder.Services.AddHostedService<PublicationExpirationWorker>();
builder.Services.AddHostedService<PublicationVideoProcessingWorker>();

var app = builder.Build();
app.UseForwardedHeaders();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<VentaMapDbContext>();
    await EnsureDatabaseSchemaAsync(db, app.Environment, applyMigrationsOnStartup);
    await EnsureUserCompatibilityColumnsAsync(db);
    await EnsureMonitorUserAsync(db);
    await SeedArgentineLocalitiesAsync(db);

    if (runSeedDataOnStartup)
    {
        await SeedData.InitializeAsync(db);
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    if (hasHttpsUrlConfigured)
    {
        app.UseHsts();
    }
}

if (hasHttpsUrlConfigured)
{
    app.UseHttpsRedirection();
}
app.Use(async (context, next) =>
{
    // Las vistas de búsqueda y de cuenta son transaccionales o dependen de
    // filtros/sesión. No son páginas de destino y sus combinaciones de URL
    // pueden estar vacías (por ejemplo, /Buscar?group=Agro). Impedir su
    // indexación evita que Google las clasifique como Soft 404.
    var isNonIndexablePath = context.Request.Path.StartsWithSegments("/Buscar", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.StartsWithSegments("/Account", StringComparison.OrdinalIgnoreCase);

    // Las URLs de depuración se usan manualmente para revisar anuncios, pero no
    // representan una URL pública alternativa que deba aparecer en buscadores.
    if (isNonIndexablePath || string.Equals(context.Request.Query["debug"], "1", StringComparison.Ordinal))
    {
        context.Response.Headers["X-Robots-Tag"] = "noindex, follow";
    }

    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    var acceptsHtml = context.Request.Headers.Accept.Any(value =>
        value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true);
    var shouldTrack = HttpMethods.IsGet(context.Request.Method)
        && acceptsHtml
        && !context.Request.Path.StartsWithSegments("/Monitor");

    if (shouldTrack)
    {
        context.RequestServices.GetRequiredService<SiteAnalyticsService>().TrackVisit(context);
    }

    await next();
});
app.MapControllers();
app.MapRazorPages();
app.MapMcp("/mcp").RequireRateLimiting("mcp-public");
app.MapGet("/MisPublicaciones", () => Results.Redirect("/MisAnuncios", permanent: true));
app.MapGet("/sitemap.xml", async (HttpContext context, VentaMapDbContext db) =>
{
    var host = context.Request.Host.Host;
    var baseUrl = string.Equals(host, "ventamap.com.ar", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".ventamap.com.ar", StringComparison.OrdinalIgnoreCase)
        ? "https://ventamap.com.ar"
        : $"{context.Request.Scheme}://{context.Request.Host}".TrimEnd('/');
    var urls = new List<(string Location, DateTime? LastModified)>
    {
        ($"{baseUrl}/", null),
        ($"{baseUrl}/Precios", null)
    };

    var now = DateTime.UtcNow;
    var publications = await db.Publications
        .AsNoTracking()
        .Where(publication => publication.IsActive
            && publication.Status == PublicationStatus.Active
            && (publication.ExpiresAtUtc == null || publication.ExpiresAtUtc > now)
            && (publication.User == null || !publication.User.IsDebugUser))
        .Select(publication => new { publication.Id, publication.CreatedAtUtc })
        .ToListAsync();
    urls.AddRange(publications.Select(publication => ($"{baseUrl}/Publications/Details/{publication.Id}", (DateTime?)publication.CreatedAtUtc)));

    var document = new System.Xml.Linq.XDocument(
        new System.Xml.Linq.XDeclaration("1.0", "utf-8", null),
        new System.Xml.Linq.XElement(
            System.Xml.Linq.XName.Get("urlset", "http://www.sitemaps.org/schemas/sitemap/0.9"),
            urls.Select(url => new System.Xml.Linq.XElement(
                System.Xml.Linq.XName.Get("url", "http://www.sitemaps.org/schemas/sitemap/0.9"),
                new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get("loc", "http://www.sitemaps.org/schemas/sitemap/0.9"), url.Location),
                url.LastModified is null
                    ? null
                    : new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get("lastmod", "http://www.sitemaps.org/schemas/sitemap/0.9"), url.LastModified.Value.ToString("yyyy-MM-dd"))))));

    return Results.Content(document.ToString(), "application/xml; charset=utf-8");
});
app.Run();

static async Task SeedArgentineLocalitiesAsync(VentaMapDbContext db)
{
    var existingKeys = new HashSet<string>(
        await db.ArgentineLocalities
            .Select(x => $"{x.Province}|{x.Locality}")
            .ToListAsync(),
        StringComparer.OrdinalIgnoreCase);

    var missing = ArgentineLocalityCatalog.All
        .Where(x => !existingKeys.Contains($"{x.Province}|{x.Locality}"))
        .Select(x => new ArgentineLocality
        {
            Locality = x.Locality,
            Province = x.Province,
            Latitude = x.Latitude,
            Longitude = x.Longitude,
            SortOrder = x.SortOrder,
            IsActive = x.IsActive
        })
        .ToList();

    if (missing.Count == 0)
    {
        return;
    }

    db.ArgentineLocalities.AddRange(missing);
    await db.SaveChangesAsync();
}

static async Task EnsureUserCompatibilityColumnsAsync(VentaMapDbContext db)
{
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose)
    {
        await connection.OpenAsync();
    }

    try
    {
        await EnsureColumnAsync(connection, "Users", "RespondsEmails", "tinyint(1) NOT NULL DEFAULT 0");
        await EnsureColumnAsync(connection, "Users", "AcceptsCalls", "tinyint(1) NOT NULL DEFAULT 0");
        await EnsureColumnAsync(connection, "Users", "RespondsWhatsApp", "tinyint(1) NOT NULL DEFAULT 0");
        await EnsureColumnAsync(connection, "Users", "AllowsSiteChat", "tinyint(1) NOT NULL DEFAULT 1");
        await EnsureColumnAsync(connection, "Users", "ContactPreference", "varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'CallsWhatsApp'");
        await EnsureColumnAsync(connection, "Users", "IsAdmin", "tinyint(1) NOT NULL DEFAULT 0");
        await EnsureColumnAsync(connection, "Users", "IsDebugUser", "tinyint(1) NOT NULL DEFAULT 0");
        await EnsureColumnAsync(connection, "Users", "CanPublish", "tinyint(1) NOT NULL DEFAULT 1");
        await EnsureColumnAsync(connection, "Users", "CanReport", "tinyint(1) NOT NULL DEFAULT 1");
        await EnsureColumnAsync(connection, "Users", "CompanyContactName", "varchar(120) CHARACTER SET utf8mb4 NULL");
        await EnsureColumnAsync(connection, "Users", "CompanyContactName2", "varchar(120) CHARACTER SET utf8mb4 NULL");
        await EnsureColumnAsync(connection, "Users", "CompanyContactPhone2", "varchar(32) CHARACTER SET utf8mb4 NULL");
        await EnsureColumnAsync(connection, "Users", "CompanyContactName3", "varchar(120) CHARACTER SET utf8mb4 NULL");
        await EnsureColumnAsync(connection, "Users", "CompanyContactPhone3", "varchar(32) CHARACTER SET utf8mb4 NULL");
        await EnsureColumnAsync(connection, "Users", "CompanyContactName4", "varchar(120) CHARACTER SET utf8mb4 NULL");
        await EnsureColumnAsync(connection, "Users", "CompanyContactPhone4", "varchar(32) CHARACTER SET utf8mb4 NULL");
    }
    finally
    {
        if (shouldClose)
        {
            await connection.CloseAsync();
        }
    }
}

static async Task EnsureDatabaseSchemaAsync(VentaMapDbContext db, IWebHostEnvironment environment, bool applyMigrationsOnStartup)
{
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != ConnectionState.Open;
    if (shouldClose)
    {
        await connection.OpenAsync();
    }

    try
    {
        var hasUsersTable = await TableExistsAsync(connection, "Users");
        var hasPublicationsTable = await TableExistsAsync(connection, "Publications");
        var hasAppTables = hasUsersTable || hasPublicationsTable || await TableExistsAsync(connection, "ArgentineLocalities");

        if (!hasAppTables)
        {
            await db.Database.MigrateAsync();
        }
        else if (environment.IsDevelopment() || applyMigrationsOnStartup)
        {
            await db.Database.MigrateAsync();
        }

        await EnsureExchangeRateSchemaAsync(connection);
        await EnsurePublicationCategoryFieldSchemaAsync(connection);
        await EnsurePublicationMediaSchemaAsync(connection);
        await EnsurePublicationExpirationSchemaAsync(connection);
        await EnsureBillingSchemaAsync(connection);
        await EnsurePublicationFavoritesSchemaAsync(connection);
        await EnsurePublicationPriceAlertsSchemaAsync(connection);
        await EnsurePublicationAnalyticsSchemaAsync(connection);
        await EnsureExpressAiSchemaAsync(connection);
        await EnsureSiteAnalyticsSchemaAsync(connection);
        await EnsurePublicationGroupTypesAsync(connection);
        await EnsurePublicationCountersSchemaAsync(connection);
        await EnsureCompanyAndSuggestionsSchemaAsync(connection);
        await EnsureReviewSchemaAsync(connection);
        await EnsureUserHeaderPublicationGroupsSchemaAsync(connection);
        await EnsureSharedPublicationListsSchemaAsync(connection);
    }
    finally
    {
        if (shouldClose)
        {
            await connection.CloseAsync();
        }
    }
}

static async Task EnsureExchangeRateSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection, """
        CREATE TABLE IF NOT EXISTS ExchangeRateQuotes (
            Id bigint NOT NULL AUTO_INCREMENT,
            Rate decimal(18,4) NOT NULL,
            Source varchar(30) NOT NULL,
            ObtainedAtUtc datetime(6) NOT NULL,
            PRIMARY KEY (Id),
            INDEX IX_ExchangeRateQuotes_ObtainedAtUtc (ObtainedAtUtc)
        ) CHARACTER SET utf8mb4;
        """);
}

static async Task<bool> HistoryHasRowsAsync(System.Data.Common.DbConnection connection)
{
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM `__EFMigrationsHistory`";
    return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
}

static async Task<bool> TableExistsAsync(System.Data.Common.DbConnection connection, string tableName)
{
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.TABLES
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = @tableName
        """;

    var tableParameter = command.CreateParameter();
    tableParameter.ParameterName = "@tableName";
    tableParameter.Value = tableName;
    command.Parameters.Add(tableParameter);

    return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
}

static async Task ExecuteNonQueryAsync(System.Data.Common.DbConnection connection, string sql)
{
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    await command.ExecuteNonQueryAsync();
}

static async Task EnsurePublicationCategoryFieldSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `PublicationCategoryFields` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `CategoryId` int NULL,
            `InternalName` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
            `Label` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
            `DataType` tinyint unsigned NOT NULL,
            `Required` tinyint(1) NOT NULL,
            `SortOrder` int NOT NULL,
            `IsActive` tinyint(1) NOT NULL,
            `OptionsCsv` varchar(1000) CHARACTER SET utf8mb4 NULL,
            `Unit` varchar(24) CHARACTER SET utf8mb4 NULL,
            `GroupId` tinyint unsigned NULL,
            `InputExample` varchar(180) CHARACTER SET utf8mb4 NULL,
            `ShowInBasicData` tinyint(1) NOT NULL DEFAULT 0,
            CONSTRAINT `PK_PublicationCategoryFields` PRIMARY KEY (`Id`)
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureColumnAsync(connection, "PublicationCategoryFields", "OptionsCsv", "varchar(1000) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "PublicationCategoryFields", "Unit", "varchar(24) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "PublicationCategoryFields", "GroupId", "tinyint unsigned NULL");
    await EnsureColumnAsync(connection, "PublicationCategoryFields", "InputExample", "varchar(180) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "PublicationCategoryFields", "ShowInBasicData", "tinyint(1) NOT NULL DEFAULT 0");

    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `PublicationCategoryFields`
        SET `Unit` = CASE `InternalName`
            WHEN 'superficie_total_m2' THEN 'm2'
            WHEN 'superficie_cubierta_m2' THEN 'm2'
            WHEN 'antiguedad_anios' THEN 'anios'
            WHEN 'expensas' THEN 'ARS'
            WHEN 'kilometros' THEN 'km'
            WHEN 'stock' THEN 'unid'
            ELSE `Unit`
        END
        WHERE `Unit` IS NULL OR `Unit` = '';
        """);

    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `PublicationCategoryFields`
        SET `ShowInBasicData` = `Required`
        WHERE `ShowInBasicData` IS NULL OR `ShowInBasicData` = 0;
        """);

    if (await TableExistsAsync(connection, "PublicationCategories"))
    {
        await ExecuteNonQueryAsync(connection,
            """
            UPDATE `PublicationCategoryFields` cf
            INNER JOIN `PublicationCategories` c ON c.`Id` = cf.`CategoryId`
            SET cf.`GroupId` = c.`Group`,
                cf.`CategoryId` = NULL
            WHERE cf.`CategoryId` IS NOT NULL AND cf.`GroupId` IS NULL;
            """);
    }

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `PublicationFieldValues` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `PublicationId` int NOT NULL,
            `CategoryFieldId` int NOT NULL,
            `ValueText` varchar(500) CHARACTER SET utf8mb4 NULL,
            `ValueNumber` decimal(18,2) NULL,
            `ValueBoolean` tinyint(1) NULL,
            CONSTRAINT `PK_PublicationFieldValues` PRIMARY KEY (`Id`)
        ) CHARACTER SET=utf8mb4;
        """);
}

static async Task EnsurePublicationMediaSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `PublicationMedia` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `PublicationId` int NOT NULL,
            `SortOrder` int NOT NULL,
            `MediaType` tinyint unsigned NOT NULL,
            `Url` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
            `IsPrimary` tinyint(1) NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_PublicationMedia` PRIMARY KEY (`Id`)
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureColumnAsync(connection, "PublicationMedia", "VideoProcessingState", "varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Ready'");
    await EnsureColumnAsync(connection, "PublicationMedia", "VideoProcessingStartedAtUtc", "datetime(6) NULL");
    await EnsureColumnAsync(connection, "PublicationMedia", "VideoProcessingFailedAtUtc", "datetime(6) NULL");

    var hasImagesCsv = await ColumnExistsAsync(connection, "Publications", "ImagesCsv");
    var hasVideoUrl = await ColumnExistsAsync(connection, "Publications", "VideoUrl");
    if (!hasImagesCsv && !hasVideoUrl)
    {
        return;
    }

    await ExecuteNonQueryAsync(connection,
        """
        INSERT INTO `PublicationMedia` (`PublicationId`, `SortOrder`, `MediaType`, `Url`, `IsPrimary`, `CreatedAtUtc`)
        SELECT
            p.`Id`,
            1,
            2,
            TRIM(p.`VideoUrl`),
            1,
            p.`CreatedAtUtc`
        FROM `Publications` p
        WHERE EXISTS (
                SELECT 1
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'Publications'
                  AND COLUMN_NAME = 'VideoUrl'
            )
          AND p.`VideoUrl` IS NOT NULL
          AND TRIM(p.`VideoUrl`) <> ''
          AND NOT EXISTS (
              SELECT 1
              FROM `PublicationMedia` pm
              WHERE pm.`PublicationId` = p.`Id`
                AND pm.`SortOrder` = 1
          );
        """);

    if (!hasImagesCsv)
    {
        return;
    }

    var imageInsertSql = hasVideoUrl
        ? """
          INSERT INTO `PublicationMedia` (`PublicationId`, `SortOrder`, `MediaType`, `Url`, `IsPrimary`, `CreatedAtUtc`)
          SELECT
              p.`Id`,
              jt.`ImageOrdinal` + CASE WHEN p.`VideoUrl` IS NOT NULL AND TRIM(p.`VideoUrl`) <> '' THEN 1 ELSE 0 END,
              1,
              TRIM(jt.`ImageUrl`),
              CASE WHEN (p.`VideoUrl` IS NULL OR TRIM(p.`VideoUrl`) = '') AND jt.`ImageOrdinal` = 1 THEN 1 ELSE 0 END,
              p.`CreatedAtUtc`
          FROM `Publications` p
          JOIN JSON_TABLE(
              CONCAT(
                  '["',
                  REPLACE(
                      REPLACE(
                          REPLACE(COALESCE(p.`ImagesCsv`, ''), '\\', '\\\\'),
                          '"',
                          '\\"'
                      ),
                      ',',
                      '","'
                  ),
                  '"]'
              ),
              '$[*]' COLUMNS (
                  `ImageOrdinal` FOR ORDINALITY,
                  `ImageUrl` VARCHAR(1000) PATH '$'
              )
          ) AS jt
          WHERE TRIM(COALESCE(jt.`ImageUrl`, '')) <> ''
            AND NOT EXISTS (
                SELECT 1
                FROM `PublicationMedia` pm
                WHERE pm.`PublicationId` = p.`Id`
                  AND pm.`SortOrder` = jt.`ImageOrdinal` + CASE WHEN p.`VideoUrl` IS NOT NULL AND TRIM(p.`VideoUrl`) <> '' THEN 1 ELSE 0 END
            );
          """
        : """
          INSERT INTO `PublicationMedia` (`PublicationId`, `SortOrder`, `MediaType`, `Url`, `IsPrimary`, `CreatedAtUtc`)
          SELECT
              p.`Id`,
              jt.`ImageOrdinal`,
              1,
              TRIM(jt.`ImageUrl`),
              CASE WHEN jt.`ImageOrdinal` = 1 THEN 1 ELSE 0 END,
              p.`CreatedAtUtc`
          FROM `Publications` p
          JOIN JSON_TABLE(
              CONCAT(
                  '["',
                  REPLACE(
                      REPLACE(
                          REPLACE(COALESCE(p.`ImagesCsv`, ''), '\\', '\\\\'),
                          '"',
                          '\\"'
                      ),
                      ',',
                      '","'
                  ),
                  '"]'
              ),
              '$[*]' COLUMNS (
                  `ImageOrdinal` FOR ORDINALITY,
                  `ImageUrl` VARCHAR(1000) PATH '$'
              )
          ) AS jt
          WHERE TRIM(COALESCE(jt.`ImageUrl`, '')) <> ''
            AND NOT EXISTS (
                SELECT 1
                FROM `PublicationMedia` pm
                WHERE pm.`PublicationId` = p.`Id`
                  AND pm.`SortOrder` = jt.`ImageOrdinal`
            );
          """;
    await ExecuteNonQueryAsync(connection, imageInsertSql);
}

static async Task EnsurePublicationExpirationSchemaAsync(System.Data.Common.DbConnection connection)
{
    await EnsureColumnAsync(connection, "Publications", "OperationType", "tinyint unsigned NULL");
    await EnsureColumnAsync(connection, "Publications", "ExpirationNoticeSentAtUtc", "datetime(6) NULL");
    await EnsureColumnAsync(connection, "Publications", "DeactivatedAtUtc", "datetime(6) NULL");
    await EnsureColumnAsync(connection, "Publications", "DeactivationReason", "varchar(80) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "Publications", "DeactivationComment", "varchar(1000) CHARACTER SET utf8mb4 NULL");

    // Las publicaciones de empresas se mantienen vigentes hasta que la empresa
    // las desactive. Esta corrección también repara instalaciones donde todavía
    // no se aplicó la migración que eliminó los vencimientos de empresas.
    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `Publications` AS p
        INNER JOIN `Users` AS u ON u.`Id` = p.`UserId`
        SET p.`ExpiresAtUtc` = NULL,
            p.`ExpirationNoticeSentAtUtc` = NULL
        WHERE u.`IsCompany` = TRUE;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `Publications` AS p
        LEFT JOIN `Users` AS u ON u.`Id` = p.`UserId`
        SET p.`ExpiresAtUtc` = DATE_ADD(p.`CreatedAtUtc`, INTERVAL 60 DAY)
        WHERE p.`ExpiresAtUtc` IS NULL
          AND (u.`Id` IS NULL OR u.`IsCompany` = FALSE);
        """);
}

static async Task EnsureMonitorUserAsync(VentaMapDbContext db)
{
    if (await db.Users.AnyAsync(x => x.Email == MonitorAccess.Email))
    {
        return;
    }

    db.Users.Add(new ApplicationUser
    {
        Name = MonitorAccess.Username,
        Email = MonitorAccess.Email,
        PasswordHash = MonitorAccess.PasswordHash,
        AuthProvider = "Local",
        Phone = string.Empty,
        ContactPreference = "None",
        AllowsSiteChat = false,
        AcceptsCalls = false,
        RespondsEmails = false,
        RespondsWhatsApp = false,
        CanPublish = false,
        CanReport = false
    });
    await db.SaveChangesAsync();
}

static async Task EnsureBillingSchemaAsync(System.Data.Common.DbConnection connection)
{
    await EnsureColumnAsync(connection, "Users", "IsBillingExempt", "tinyint NOT NULL DEFAULT 0");
    await ExecuteNonQueryAsync(connection,
        "ALTER TABLE `Users` MODIFY `IsBillingExempt` tinyint NOT NULL DEFAULT 0;");
    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `Publications`
        SET `Status` = CASE `Status`
            WHEN 'Activa' THEN 'Active'
            WHEN 'Pendiente de pago' THEN 'PendingPayment'
            WHEN 'Baja solicitada' THEN 'DeactivationRequested'
            WHEN 'Eliminado por usuario' THEN 'OwnerDeleted'
            WHEN 'Vencida' THEN 'Expired'
            WHEN 'En papelera' THEN 'InTrash'
            ELSE `Status`
        END;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `BillingCharges` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `UserId` int NOT NULL,
            `Type` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
            `Amount` decimal(18,2) NOT NULL,
            `BillingMonthUtc` datetime(6) NOT NULL,
            `Status` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
            `Description` varchar(180) CHARACTER SET utf8mb4 NOT NULL,
            `Reference` varchar(100) CHARACTER SET utf8mb4 NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            `PaidAtUtc` datetime(6) NULL,
            `MercadoPagoPaymentId` varchar(180) CHARACTER SET utf8mb4 NULL,
            CONSTRAINT `PK_BillingCharges` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_BillingCharges_Users_UserId`
                FOREIGN KEY (`UserId`) REFERENCES `Users` (`Id`) ON DELETE CASCADE
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureColumnAsync(connection, "BillingCharges", "PublicationId", "int NULL");
    await EnsureIndexAsync(connection, "BillingCharges", "IX_BillingCharges_UserId_Type_Month_Reference", "CREATE UNIQUE INDEX `IX_BillingCharges_UserId_Type_Month_Reference` ON `BillingCharges` (`UserId`, `Type`, `BillingMonthUtc`, `Reference`)");
    await EnsureIndexAsync(connection, "BillingCharges", "IX_BillingCharges_UserId_Status_Month", "CREATE INDEX `IX_BillingCharges_UserId_Status_Month` ON `BillingCharges` (`UserId`, `Status`, `BillingMonthUtc`)");

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `BillingRates` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `ChargeType` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
            `Amount` decimal(18,2) NOT NULL,
            `EffectiveFromUtc` datetime(6) NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_BillingRates` PRIMARY KEY (`Id`),
            UNIQUE KEY `IX_BillingRates_ChargeType_EffectiveFromUtc` (`ChargeType`, `EffectiveFromUtc`)
        ) CHARACTER SET=utf8mb4;
        """);
    await ExecuteNonQueryAsync(connection,
        """
        INSERT INTO `BillingRates` (`ChargeType`, `Amount`, `EffectiveFromUtc`, `CreatedAtUtc`)
        SELECT 'PersonPublication', 3000.00, '2026-09-01 00:00:00', UTC_TIMESTAMP(6)
        WHERE NOT EXISTS (SELECT 1 FROM `BillingRates` WHERE `ChargeType` = 'PersonPublication');
        """);
    await ExecuteNonQueryAsync(connection,
        """
        INSERT INTO `BillingRates` (`ChargeType`, `Amount`, `EffectiveFromUtc`, `CreatedAtUtc`)
        SELECT 'CompanyMonthlyPlan', 50000.00, '2026-09-01 00:00:00', UTC_TIMESTAMP(6)
        WHERE NOT EXISTS (SELECT 1 FROM `BillingRates` WHERE `ChargeType` = 'CompanyMonthlyPlan');
        """);
}

static async Task EnsureCompanyAndSuggestionsSchemaAsync(System.Data.Common.DbConnection connection)
{
    await EnsureColumnAsync(connection, "Users", "CompanyIndustry", "varchar(120) CHARACTER SET utf8mb4 NULL");
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `CompanyIndustries` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `Name` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
            `IsActive` tinyint(1) NOT NULL DEFAULT 1,
            `SortOrder` int NOT NULL DEFAULT 0,
            CONSTRAINT `PK_CompanyIndustries` PRIMARY KEY (`Id`),
            CONSTRAINT `IX_CompanyIndustries_Name` UNIQUE (`Name`)
        ) CHARACTER SET=utf8mb4;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        INSERT IGNORE INTO `CompanyIndustries` (`Name`, `IsActive`, `SortOrder`) VALUES
            ('Inmobiliaria', 1, 10), ('Constructora', 1, 20), ('Aberturas', 1, 30),
            ('Corralon', 1, 40), ('Ferreteria', 1, 50), ('Materiales de construcción', 1, 60),
            ('Rodados', 1, 70), ('Broker Náutico', 1, 75), ('Muebles y decoración', 1, 80), ('Servicios', 1, 90), ('Otro', 1, 100);
        """);
    await EnsureColumnAsync(connection, "Users", "CompanyHeroBackgroundUrl", "varchar(260) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "Users", "CompanyLogoUrl", "varchar(260) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "Users", "CompanyName", "varchar(160) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "Users", "CompanySlug", "varchar(180) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "Users", "CompanyTagline", "varchar(180) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "Users", "IsCompany", "tinyint(1) NOT NULL DEFAULT 0");

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `SiteSuggestions` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `UserId` int NULL,
            `SenderName` varchar(120) CHARACTER SET utf8mb4 NULL,
            `SenderEmail` varchar(160) CHARACTER SET utf8mb4 NULL,
            `Message` varchar(2000) CHARACTER SET utf8mb4 NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_SiteSuggestions` PRIMARY KEY (`Id`)
        ) CHARACTER SET=utf8mb4;
        """);
}

static async Task EnsureSharedPublicationListsSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `SharedPublicationLists` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `UserId` int NOT NULL,
            `Name` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
            `Slug` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
            `DefaultMode` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Galeria',
            `CreatedAtUtc` datetime(6) NOT NULL,
            `UpdatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_SharedPublicationLists` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_SharedPublicationLists_Users_UserId`
                FOREIGN KEY (`UserId`) REFERENCES `Users` (`Id`) ON DELETE CASCADE
        ) CHARACTER SET=utf8mb4;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `SharedPublicationListItems` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `SharedPublicationListId` int NOT NULL,
            `PublicationId` int NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_SharedPublicationListItems` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_SharedListItems_List`
                FOREIGN KEY (`SharedPublicationListId`) REFERENCES `SharedPublicationLists` (`Id`) ON DELETE CASCADE,
            CONSTRAINT `FK_SharedPublicationListItems_Publications_PublicationId`
                FOREIGN KEY (`PublicationId`) REFERENCES `Publications` (`Id`) ON DELETE CASCADE
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureColumnAsync(
        connection,
        "SharedPublicationLists",
        "DefaultMode",
        "varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Galeria'");

    await EnsureIndexAsync(connection, "SharedPublicationLists", "IX_SharedPublicationLists_Slug", "CREATE UNIQUE INDEX `IX_SharedPublicationLists_Slug` ON `SharedPublicationLists` (`Slug`)");
    await EnsureIndexAsync(connection, "SharedPublicationLists", "IX_SharedPublicationLists_UserId_Name", "CREATE INDEX `IX_SharedPublicationLists_UserId_Name` ON `SharedPublicationLists` (`UserId`, `Name`)");
    await EnsureIndexAsync(connection, "SharedPublicationListItems", "IX_SharedListItems_List_Publication", "CREATE UNIQUE INDEX `IX_SharedListItems_List_Publication` ON `SharedPublicationListItems` (`SharedPublicationListId`, `PublicationId`)");
    await EnsureIndexAsync(connection, "SharedPublicationListItems", "IX_SharedPublicationListItems_PublicationId", "CREATE INDEX `IX_SharedPublicationListItems_PublicationId` ON `SharedPublicationListItems` (`PublicationId`)");
}

static async Task EnsureReviewSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `VentaMapParameters` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `Key` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
            `Value` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
            `DataType` varchar(30) CHARACTER SET utf8mb4 NOT NULL,
            `Description` varchar(300) CHARACTER SET utf8mb4 NULL,
            `UpdatedAtUtc` datetime(6) NOT NULL,
            `UpdatedByUserId` int NULL,
            CONSTRAINT `PK_VentaMapParameters` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_VentaMapParameters_Users_UpdatedByUserId`
                FOREIGN KEY (`UpdatedByUserId`) REFERENCES `Users` (`Id`) ON DELETE SET NULL
        ) CHARACTER SET=utf8mb4;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `VerifiedOperations` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `PublicationId` int NOT NULL,
            `OperationType` tinyint unsigned NULL,
            `AdvertiserUserId` int NOT NULL,
            `CounterpartyUserId` int NULL,
            `CounterpartyEmail` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
            `CounterpartyKind` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
            `Status` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
            `ResponseTokenHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
            `ResponseTokenExpiresAtUtc` datetime(6) NOT NULL,
            `CounterpartyReportedProblem` tinyint(1) NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            `CounterpartyRespondedAtUtc` datetime(6) NULL,
            `ConfirmedAtUtc` datetime(6) NULL,
            CONSTRAINT `PK_VerifiedOperations` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_VerifiedOperations_Publications_PublicationId`
                FOREIGN KEY (`PublicationId`) REFERENCES `Publications` (`Id`) ON DELETE RESTRICT,
            CONSTRAINT `FK_VerifiedOperations_Users_AdvertiserUserId`
                FOREIGN KEY (`AdvertiserUserId`) REFERENCES `Users` (`Id`) ON DELETE RESTRICT,
            CONSTRAINT `FK_VerifiedOperations_Users_CounterpartyUserId`
                FOREIGN KEY (`CounterpartyUserId`) REFERENCES `Users` (`Id`) ON DELETE SET NULL
        ) CHARACTER SET=utf8mb4;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `OperationReviews` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `VerifiedOperationId` int NOT NULL,
            `ReviewerUserId` int NOT NULL,
            `ReviewedUserId` int NOT NULL,
            `ReviewedRole` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
            `Stars` tinyint unsigned NULL,
            `Comment` varchar(1000) CHARACTER SET utf8mb4 NULL,
            `DeclinedToRate` tinyint(1) NOT NULL,
            `SubmittedAtUtc` datetime(6) NOT NULL,
            `PublishAtUtc` datetime(6) NULL,
            `ModerationStatus` varchar(30) CHARACTER SET utf8mb4 NOT NULL,
            CONSTRAINT `PK_OperationReviews` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_OperationReviews_VerifiedOperations_VerifiedOperationId`
                FOREIGN KEY (`VerifiedOperationId`) REFERENCES `VerifiedOperations` (`Id`) ON DELETE CASCADE,
            CONSTRAINT `FK_OperationReviews_Users_ReviewedUserId`
                FOREIGN KEY (`ReviewedUserId`) REFERENCES `Users` (`Id`) ON DELETE RESTRICT,
            CONSTRAINT `FK_OperationReviews_Users_ReviewerUserId`
                FOREIGN KEY (`ReviewerUserId`) REFERENCES `Users` (`Id`) ON DELETE RESTRICT
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureIndexAsync(connection, "VentaMapParameters", "IX_VentaMapParameters_Key", "CREATE UNIQUE INDEX `IX_VentaMapParameters_Key` ON `VentaMapParameters` (`Key`)");
    await EnsureIndexAsync(connection, "VentaMapParameters", "IX_VentaMapParameters_UpdatedByUserId", "CREATE INDEX `IX_VentaMapParameters_UpdatedByUserId` ON `VentaMapParameters` (`UpdatedByUserId`)");
    await EnsureIndexAsync(connection, "VerifiedOperations", "IX_VerifiedOperations_ResponseTokenHash", "CREATE UNIQUE INDEX `IX_VerifiedOperations_ResponseTokenHash` ON `VerifiedOperations` (`ResponseTokenHash`)");
    await EnsureIndexAsync(connection, "VerifiedOperations", "IX_VerifiedOperations_AdvertiserUserId", "CREATE INDEX `IX_VerifiedOperations_AdvertiserUserId` ON `VerifiedOperations` (`AdvertiserUserId`)");
    await EnsureIndexAsync(connection, "VerifiedOperations", "IX_VerifiedOperations_CounterpartyEmail_Status", "CREATE INDEX `IX_VerifiedOperations_CounterpartyEmail_Status` ON `VerifiedOperations` (`CounterpartyEmail`, `Status`)");
    await EnsureIndexAsync(connection, "VerifiedOperations", "IX_VerifiedOperations_CounterpartyUserId", "CREATE INDEX `IX_VerifiedOperations_CounterpartyUserId` ON `VerifiedOperations` (`CounterpartyUserId`)");
    await EnsureIndexAsync(connection, "VerifiedOperations", "IX_VerifiedOperations_PublicationId_Status", "CREATE INDEX `IX_VerifiedOperations_PublicationId_Status` ON `VerifiedOperations` (`PublicationId`, `Status`)");
    await EnsureIndexAsync(connection, "OperationReviews", "IX_OperationReviews_VerifiedOperationId_ReviewerUserId", "CREATE UNIQUE INDEX `IX_OperationReviews_VerifiedOperationId_ReviewerUserId` ON `OperationReviews` (`VerifiedOperationId`, `ReviewerUserId`)");
    await EnsureIndexAsync(connection, "OperationReviews", "IX_OperationReviews_ReviewedUserId_ReviewedRole_SubmittedAtUtc", "CREATE INDEX `IX_OperationReviews_ReviewedUserId_ReviewedRole_SubmittedAtUtc` ON `OperationReviews` (`ReviewedUserId`, `ReviewedRole`, `SubmittedAtUtc`)");
    await EnsureIndexAsync(connection, "OperationReviews", "IX_OperationReviews_ReviewerUserId", "CREATE INDEX `IX_OperationReviews_ReviewerUserId` ON `OperationReviews` (`ReviewerUserId`)");

    await ExecuteNonQueryAsync(connection,
        """
        INSERT IGNORE INTO `VentaMapParameters`
            (`Key`, `Value`, `DataType`, `Description`, `UpdatedAtUtc`, `UpdatedByUserId`)
        VALUES
            ('Reviews.Enabled', 'true', 'Boolean', 'Activa el sistema de operaciones y reseñas.', UTC_TIMESTAMP(6), NULL),
            ('Reviews.Advertiser.Enabled', 'true', 'Boolean', 'Permite reseñar y mostrar la reputacion de anunciantes.', UTC_TIMESTAMP(6), NULL),
            ('Reviews.Counterparty.Enabled', 'true', 'Boolean', 'Permite reseñar y mostrar la reputacion de contrapartes.', UTC_TIMESTAMP(6), NULL),
            ('Reviews.EmailNotifications.Enabled', 'true', 'Boolean', 'Envia emails de confirmacion de operaciones.', UTC_TIMESTAMP(6), NULL),
            ('Reviews.DisplayExisting.Enabled', 'true', 'Boolean', 'Muestra reseñas publicadas existentes.', UTC_TIMESTAMP(6), NULL),
            ('Reviews.PublicationDelayDays', '7', 'Integer', 'Dias de espera antes de publicar las respuestas.', UTC_TIMESTAMP(6), NULL),
            ('Reviews.ResponseDeadlineDays', '14', 'Integer', 'Dias maximos para esperar la respuesta de la otra persona.', UTC_TIMESTAMP(6), NULL),
            ('Publications.Personal.DurationDays', '60', 'Integer', 'Dias de vigencia de los anuncios publicados por personas.', UTC_TIMESTAMP(6), NULL),
            ('ExpressAi.Enabled', 'true', 'Boolean', 'Activa Publicacion Express con IA.', UTC_TIMESTAMP(6), NULL),
            ('ExpressAi.PerUserDailyLimit', '15', 'Integer', 'Maximo de analisis Express con IA por usuario y por dia UTC.', UTC_TIMESTAMP(6), NULL),
            ('ExpressAi.GlobalDailyLimit', '300', 'Integer', 'Maximo global de analisis Express con IA por dia UTC.', UTC_TIMESTAMP(6), NULL),
            ('PaidSite.Enabled', 'false', 'Boolean', 'Activa las leyendas, los cargos y los bloqueos de facturación del sitio.', UTC_TIMESTAMP(6), NULL);
        """);
}

static async Task EnsureExpressAiSchemaAsync(System.Data.Common.DbConnection connection)
{
    await EnsureColumnAsync(connection, "Publications", "CreatedWithAi", "tinyint(1) NOT NULL DEFAULT 0");
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `ExpressAiAnalysisUsages` (
            `Id` bigint NOT NULL AUTO_INCREMENT,
            `UserId` int NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_ExpressAiAnalysisUsages` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_ExpressAiAnalysisUsages_Users_UserId`
                FOREIGN KEY (`UserId`) REFERENCES `Users` (`Id`) ON DELETE CASCADE
        ) CHARACTER SET=utf8mb4;
        """);
    await EnsureIndexAsync(connection, "ExpressAiAnalysisUsages", "IX_ExpressAiAnalysisUsages_UserId_CreatedAtUtc", "CREATE INDEX `IX_ExpressAiAnalysisUsages_UserId_CreatedAtUtc` ON `ExpressAiAnalysisUsages` (`UserId`, `CreatedAtUtc`)");
    await EnsureIndexAsync(connection, "ExpressAiAnalysisUsages", "IX_ExpressAiAnalysisUsages_CreatedAtUtc", "CREATE INDEX `IX_ExpressAiAnalysisUsages_CreatedAtUtc` ON `ExpressAiAnalysisUsages` (`CreatedAtUtc`)");
}

static async Task EnsurePublicationCountersSchemaAsync(System.Data.Common.DbConnection connection)
{
    await EnsureColumnAsync(connection, "Publications", "UniqueViewCount", "int NOT NULL DEFAULT 0");
    await EnsureColumnAsync(connection, "Publications", "UniqueFavoriteCount", "int NOT NULL DEFAULT 0");

    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `Publications` p
        SET `UniqueViewCount` = (
            SELECT COUNT(*)
            FROM `PublicationViews` pv
            WHERE pv.`PublicationId` = p.`Id`
        )
        WHERE EXISTS (
            SELECT 1
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'PublicationViews'
        );
        """);

    await ExecuteNonQueryAsync(connection,
        """
        UPDATE `Publications` p
        SET `UniqueFavoriteCount` = (
            SELECT COUNT(*)
            FROM `PublicationFavorites` pf
            WHERE pf.`PublicationId` = p.`Id`
        )
        WHERE EXISTS (
            SELECT 1
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'PublicationFavorites'
        );
        """);
}

static async Task EnsurePublicationFavoritesSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `PublicationFavorites` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `PublicationId` int NOT NULL,
            `UserId` int NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_PublicationFavorites` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_PublicationFavorites_Publications_PublicationId`
                FOREIGN KEY (`PublicationId`) REFERENCES `Publications` (`Id`) ON DELETE CASCADE,
            CONSTRAINT `FK_PublicationFavorites_Users_UserId`
                FOREIGN KEY (`UserId`) REFERENCES `Users` (`Id`) ON DELETE CASCADE
        ) CHARACTER SET=utf8mb4;
        """);

    await ExecuteNonQueryAsync(connection,
        """
        INSERT INTO `PublicationFavorites` (`PublicationId`, `UserId`, `CreatedAtUtc`)
        SELECT favorites.`PublicationId`, favorites.`UserId`, MIN(favorites.`CreatedAtUtc`) AS `CreatedAtUtc`
        FROM (
            SELECT fli.`PublicationId`, fl.`UserId`, fli.`CreatedAtUtc`
            FROM `FavoriteListItems` fli
            INNER JOIN `FavoriteLists` fl ON fl.`Id` = fli.`FavoriteListId`
        ) favorites
        LEFT JOIN `PublicationFavorites` pf
            ON pf.`PublicationId` = favorites.`PublicationId`
           AND pf.`UserId` = favorites.`UserId`
        WHERE pf.`Id` IS NULL
        GROUP BY favorites.`PublicationId`, favorites.`UserId`;
        """);

    await EnsureIndexAsync(connection, "PublicationFavorites", "IX_PublicationFavorites_PublicationId_UserId", "CREATE UNIQUE INDEX `IX_PublicationFavorites_PublicationId_UserId` ON `PublicationFavorites` (`PublicationId`, `UserId`)");
    await EnsureIndexAsync(connection, "PublicationFavorites", "IX_PublicationFavorites_CreatedAtUtc", "CREATE INDEX `IX_PublicationFavorites_CreatedAtUtc` ON `PublicationFavorites` (`CreatedAtUtc`)");
    await EnsureIndexAsync(connection, "PublicationFavorites", "IX_PublicationFavorites_UserId", "CREATE INDEX `IX_PublicationFavorites_UserId` ON `PublicationFavorites` (`UserId`)");
}

static async Task EnsurePublicationPriceAlertsSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `PublicationPriceAlerts` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `PublicationId` int NOT NULL,
            `UserId` int NOT NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_PublicationPriceAlerts` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_PublicationPriceAlerts_Publications_PublicationId` FOREIGN KEY (`PublicationId`) REFERENCES `Publications` (`Id`) ON DELETE CASCADE,
            CONSTRAINT `FK_PublicationPriceAlerts_Users_UserId` FOREIGN KEY (`UserId`) REFERENCES `Users` (`Id`) ON DELETE CASCADE
        ) CHARACTER SET=utf8mb4;
        """);
    await EnsureIndexAsync(connection, "PublicationPriceAlerts", "IX_PublicationPriceAlerts_PublicationId_UserId", "CREATE UNIQUE INDEX `IX_PublicationPriceAlerts_PublicationId_UserId` ON `PublicationPriceAlerts` (`PublicationId`, `UserId`)");
}

static async Task EnsurePublicationAnalyticsSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `PublicationViews` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `PublicationId` int NOT NULL,
            `ViewerUserId` int NULL,
            `AnonymousFingerprint` varchar(64) CHARACTER SET utf8mb4 NULL,
            `CreatedAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_PublicationViews` PRIMARY KEY (`Id`),
            CONSTRAINT `FK_PublicationViews_Publications_PublicationId`
                FOREIGN KEY (`PublicationId`) REFERENCES `Publications` (`Id`) ON DELETE CASCADE,
            CONSTRAINT `FK_PublicationViews_Users_ViewerUserId`
                FOREIGN KEY (`ViewerUserId`) REFERENCES `Users` (`Id`) ON DELETE SET NULL
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureIndexAsync(connection, "PublicationViews", "IX_PublicationViews_CreatedAtUtc", "CREATE INDEX `IX_PublicationViews_CreatedAtUtc` ON `PublicationViews` (`CreatedAtUtc`)");
    await EnsureIndexAsync(connection, "PublicationViews", "IX_PublicationViews_PublicationId_ViewerUserId", "CREATE UNIQUE INDEX `IX_PublicationViews_PublicationId_ViewerUserId` ON `PublicationViews` (`PublicationId`, `ViewerUserId`)");
    await EnsureIndexAsync(connection, "PublicationViews", "IX_PublicationViews_PublicationId_AnonymousFingerprint", "CREATE UNIQUE INDEX `IX_PublicationViews_PublicationId_AnonymousFingerprint` ON `PublicationViews` (`PublicationId`, `AnonymousFingerprint`)");
    await EnsureIndexAsync(connection, "PublicationViews", "IX_PublicationViews_ViewerUserId", "CREATE INDEX `IX_PublicationViews_ViewerUserId` ON `PublicationViews` (`ViewerUserId`)");
}

static async Task EnsureSiteAnalyticsSchemaAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `SiteVisits` (
            `Id` int NOT NULL AUTO_INCREMENT,
            `VisitorHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
            `VisitedOn` datetime(6) NOT NULL,
            `AcquisitionChannel` varchar(32) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'other',
            `CampaignSource` varchar(120) CHARACTER SET utf8mb4 NULL,
            `CampaignMedium` varchar(120) CHARACTER SET utf8mb4 NULL,
            `CampaignName` varchar(160) CHARACTER SET utf8mb4 NULL,
            `ReferrerHost` varchar(255) CHARACTER SET utf8mb4 NULL,
            CONSTRAINT `PK_SiteVisits` PRIMARY KEY (`Id`)
        ) CHARACTER SET=utf8mb4;
        """);

    await EnsureColumnAsync(connection, "SiteVisits", "AcquisitionChannel", "varchar(32) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'other'");
    await EnsureColumnAsync(connection, "SiteVisits", "CampaignSource", "varchar(120) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "SiteVisits", "CampaignMedium", "varchar(120) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "SiteVisits", "CampaignName", "varchar(160) CHARACTER SET utf8mb4 NULL");
    await EnsureColumnAsync(connection, "SiteVisits", "ReferrerHost", "varchar(255) CHARACTER SET utf8mb4 NULL");
    await EnsureIndexAsync(connection, "SiteVisits", "IX_SiteVisits_VisitorHash_VisitedOn", "CREATE UNIQUE INDEX `IX_SiteVisits_VisitorHash_VisitedOn` ON `SiteVisits` (`VisitorHash`, `VisitedOn`)");
    await EnsureIndexAsync(connection, "SiteVisits", "IX_SiteVisits_VisitedOn", "CREATE INDEX `IX_SiteVisits_VisitedOn` ON `SiteVisits` (`VisitedOn`)");
    await EnsureIndexAsync(connection, "SiteVisits", "IX_SiteVisits_VisitedOn_AcquisitionChannel", "CREATE INDEX `IX_SiteVisits_VisitedOn_AcquisitionChannel` ON `SiteVisits` (`VisitedOn`, `AcquisitionChannel`)");

    await ExecuteNonQueryAsync(connection,
        """
        CREATE TABLE IF NOT EXISTS `SiteExperienceEvents` (
            `Id` bigint NOT NULL AUTO_INCREMENT,
            `VisitorHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
            `SessionHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
            `EventName` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
            `Button` varchar(64) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
            `AcquisitionChannel` varchar(32) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'other',
            `Route` varchar(512) CHARACTER SET utf8mb4 NOT NULL,
            `OccurredAtUtc` datetime(6) NOT NULL,
            CONSTRAINT `PK_SiteExperienceEvents` PRIMARY KEY (`Id`)
        ) CHARACTER SET=utf8mb4;
        """);
    await EnsureColumnAsync(connection, "SiteExperienceEvents", "AcquisitionChannel", "varchar(32) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'other'");
    await EnsureIndexAsync(connection, "SiteExperienceEvents", "IX_SiteExperienceEvents_Visitor_Session_Event_Button_Route", "CREATE UNIQUE INDEX `IX_SiteExperienceEvents_Visitor_Session_Event_Button_Route` ON `SiteExperienceEvents` (`VisitorHash`, `SessionHash`, `EventName`, `Button`, `Route`)");
    await EnsureIndexAsync(connection, "SiteExperienceEvents", "IX_SiteExperienceEvents_OccurredAtUtc", "CREATE INDEX `IX_SiteExperienceEvents_OccurredAtUtc` ON `SiteExperienceEvents` (`OccurredAtUtc`)");
    await EnsureIndexAsync(connection, "SiteExperienceEvents", "IX_SiteExperienceEvents_OccurredAtUtc_AcquisitionChannel", "CREATE INDEX `IX_SiteExperienceEvents_OccurredAtUtc_AcquisitionChannel` ON `SiteExperienceEvents` (`OccurredAtUtc`, `AcquisitionChannel`)");
}

static async Task EnsurePublicationGroupTypesAsync(System.Data.Common.DbConnection connection)
{
    await ExecuteNonQueryAsync(connection,
        """
        INSERT INTO `PublicationGroupTypes` (`Id`, `Name`, `SortOrder`, `IsActive`)
        VALUES
            (6, 'Generales', 6, TRUE),
            (7, 'Moda', 7, TRUE)
        ON DUPLICATE KEY UPDATE
            `Name` = VALUES(`Name`),
            `SortOrder` = VALUES(`SortOrder`),
            `IsActive` = TRUE;
        """);
}

static async Task EnsureColumnAsync(System.Data.Common.DbConnection connection, string tableName, string columnName, string definition)
{
    await using var check = connection.CreateCommand();
    check.CommandText = """
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = @tableName
          AND COLUMN_NAME = @columnName
        """;

    var tableParameter = check.CreateParameter();
    tableParameter.ParameterName = "@tableName";
    tableParameter.Value = tableName;
    check.Parameters.Add(tableParameter);

    var columnParameter = check.CreateParameter();
    columnParameter.ParameterName = "@columnName";
    columnParameter.Value = columnName;
    check.Parameters.Add(columnParameter);

    var exists = Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
    if (exists)
    {
        return;
    }

    await using var alter = connection.CreateCommand();
    alter.CommandText = $"ALTER TABLE `{tableName}` ADD COLUMN `{columnName}` {definition}";
    await alter.ExecuteNonQueryAsync();
}

static async Task EnsureUserHeaderPublicationGroupsSchemaAsync(System.Data.Common.DbConnection connection)
{
    if (!await TableExistsAsync(connection, "Users"))
    {
        return;
    }

    await EnsureColumnAsync(
        connection,
        "Users",
        "HeaderPublicationGroupsCsv",
        "varchar(120) CHARACTER SET utf8mb4 NULL");
}

static async Task EnsureIndexAsync(System.Data.Common.DbConnection connection, string tableName, string indexName, string createSql)
{
    await using var check = connection.CreateCommand();
    check.CommandText = """
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.STATISTICS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = @tableName
          AND INDEX_NAME = @indexName
        """;

    var tableParameter = check.CreateParameter();
    tableParameter.ParameterName = "@tableName";
    tableParameter.Value = tableName;
    check.Parameters.Add(tableParameter);

    var indexParameter = check.CreateParameter();
    indexParameter.ParameterName = "@indexName";
    indexParameter.Value = indexName;
    check.Parameters.Add(indexParameter);

    var exists = Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
    if (exists)
    {
        return;
    }

    await ExecuteNonQueryAsync(connection, createSql);
}

static async Task<bool> ColumnExistsAsync(System.Data.Common.DbConnection connection, string tableName, string columnName)
{
    await using var check = connection.CreateCommand();
    check.CommandText = """
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = @tableName
          AND COLUMN_NAME = @columnName
        """;

    var tableParameter = check.CreateParameter();
    tableParameter.ParameterName = "@tableName";
    tableParameter.Value = tableName;
    check.Parameters.Add(tableParameter);

    var columnParameter = check.CreateParameter();
    columnParameter.ParameterName = "@columnName";
    columnParameter.Value = columnName;
    check.Parameters.Add(columnParameter);

    return Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
}

static string BuildContactPreference(bool respondsEmails, bool acceptsCalls, bool respondsWhatsApp)
{
    var preferences = new List<string>();
    if (respondsEmails)
    {
        preferences.Add("Email");
    }

    if (acceptsCalls)
    {
        preferences.Add("Calls");
    }

    if (respondsWhatsApp)
    {
        preferences.Add("WhatsApp");
    }

    return preferences.Count == 0 ? "None" : string.Join("|", preferences);
}

static bool GetBooleanSetting(ConfigurationManager configuration, string key)
{
    var value = configuration[key];
    return bool.TryParse(value, out var parsed) && parsed;
}
