using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services;

namespace NovguGuide.Server;

/// <summary>Сборка приложения. Тесты вызывают <see cref="Build"/> с собственной конфигурацией (TestServer).</summary>
public static class GuideHost
{
    /// <param name="customize">Настройка до регистрации сервисов (конфигурация, логирование, TestServer).</param>
    /// <param name="overrideServices">Замена регистраций после AddGuide (тесты: стабы провайдеров).</param>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? customize = null, Action<IServiceCollection, GuideOptions>? overrideServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        customize?.Invoke(builder);

        var options = builder.Configuration.GetSection("Guide").Get<GuideOptions>() ?? new GuideOptions();
        var limits = options.Limits;

        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(j => GuideJson.Configure(j.SerializerOptions));
        builder.Services.Configure<RouteHandlerOptions>(r => r.ThrowOnBadRequest = true);
        builder.Services.Configure<FormOptions>(f => f.MultipartBodyLengthLimit = limits.MaxPhotoBytes + 1024 * 1024);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = limits.MaxPhotoBytes + 2 * 1024 * 1024);
        ConfigureHotSwap(builder);
        builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info.Title = "NovguGuide AI Guide API";
            doc.Info.Version = "v1";
            doc.Info.Description = "Stateless API ИИ-гида: распознавание, карточки, хронология, маршруты, тесты. Ошибки — Problem Details с полями code и traceId.";
            return Task.CompletedTask;
        }));
        builder.Services.AddRateLimiter(r =>
        {
            r.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                ctx.Request.Path.StartsWithSegments("/health")
                    ? RateLimitPartition.GetNoLimiter("health")
                    : RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = Math.Max(1, limits.RequestsPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
                    }));
            r.OnRejected = async (ctx, ct) =>
            {
                ctx.HttpContext.Response.Headers.RetryAfter = "60";
                await Problems.WriteAsync(ctx.HttpContext, 429, "rate_limited", "Слишком много запросов. Повторите позже.", null);
            };
        });
        WebHosting.AddServices(builder);
        builder.Services.AddGuide(options);
        builder.Services.AddFastCard(builder.Configuration);
        // API v1: рассказ по блокам (пайплайн StoryLab). Свой экземпляр GuideOptions: StoryRoutes настраивает каталог под себя.
        var story = (builder.Configuration.GetSection("Guide:Story").Get<V1.StoryServerOptions>() ?? new V1.StoryServerOptions()).LoadSecrets(builder.Environment.ContentRootPath);
        if (!Path.IsPathRooted(story.CacheDir)) story.CacheDir = Path.Combine(builder.Environment.ContentRootPath, story.CacheDir);
        builder.Services.AddSingleton(story);
        builder.Services.AddSingleton(sp =>
        {
            var http = NovguGuide.Guide.Providers.OutboundProxy.Client(options.Proxy, TimeSpan.FromSeconds(20));
            http.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            return new V1.PlaceDescriber(http, options, sp.GetRequiredService<ILogger<V1.PlaceDescriber>>());
        });
        builder.Services.AddSingleton(sp => new V1.ProxyHealth(options, sp.GetRequiredService<ILogger<V1.ProxyHealth>>()));
        builder.Services.AddSingleton(sp =>
        {
            var http = NovguGuide.Guide.Providers.OutboundProxy.Client(options.Proxy, TimeSpan.FromSeconds(20));
            http.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            return new V1.PlacePhotos(http, options, sp.GetRequiredService<ILogger<V1.PlacePhotos>>());
        });
        builder.Services.AddSingleton(sp =>
        {
            var http = NovguGuide.Guide.Providers.OutboundProxy.Client(options.Proxy, TimeSpan.FromSeconds(30));
            http.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            return new V1.PlaceFame(http, options, sp.GetRequiredService<ILogger<V1.PlaceFame>>());
        });
        builder.Services.AddSingleton(sp => new V1.StoryEngine(story, builder.Configuration.GetSection("Guide").Get<GuideOptions>() ?? new GuideOptions(),
            sp.GetRequiredService<ProviderSet>().Catalog, sp.GetRequiredService<ILogger<V1.StoryEngine>>(), describer: sp.GetRequiredService<V1.PlaceDescriber>(),
            photos: sp.GetRequiredService<V1.PlacePhotos>()));
        overrideServices?.Invoke(builder.Services, options);

        var app = builder.Build();
        // Прогрев каталога города (OSM): первый пользователь не ждёт Overpass 30–80 с. В фоне, сбой не мешает старту.
        if (options.Catalog.CityRadiusMeters > 0)
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                try
                {
                    if (app.Services.GetRequiredService<ProviderSet>().Catalog is NovguGuide.Guide.Providers.Real.OsmCatalog osm && await osm.CityAsync(app.Lifetime.ApplicationStopping) is { } city)
                    {
                        // известность мест (sitelinks Wikidata) — для ценности в подборе и маршруте; потом фото ленты «рядом»
                        var fame = app.Services.GetRequiredService<V1.PlaceFame>();
                        NovguGuide.Guide.Services.PlaceValue.SitelinksLookup = fame.Sitelinks;
                        NovguGuide.Guide.Services.PlaceValue.ViewsLookup = fame.Views;
                        NovguGuide.Guide.Services.PlaceNames.LabelLookup = fame.Label;
                        await fame.WarmAsync(city.Select(c => c.Object));
                        await app.Services.GetRequiredService<V1.PlacePhotos>().WarmAsync(city.Select(c => c.Object));   // фото ленты «рядом» — заранее
                    }
                }
                catch (Exception ex) { app.Logger.LogWarning("Прогрев каталога города не удался: {Message}", ex.Message); }
            }));
        WebHosting.UseForwarded(app);
        var web = WebHosting.WebRoot(app);
        if (web is not null) WebHosting.UseStatic(app, web);
        // Метрики вызовов модели — самый внешний слой: заголовки X-Guide-* есть и у ответов с ошибкой.
        app.UseMiddleware<LlmMetricsMiddleware>();
        app.UseMiddleware<ErrorAndTimeoutMiddleware>();
        // Лимит одновременных вызовов модели на один HTTP-запрос (Llm:MaxParallelPerRequest).
        app.Use(async (ctx, next) =>
        {
            using (ctx.RequestServices.GetRequiredService<NovguGuide.Guide.Llm.GuideLlm>().BeginRequest()) await next(ctx);
        });
        app.UseRateLimiter();
        app.MapOpenApi("/openapi/{documentName}.json");
        MapEndpoints(app, options, web is null);
        V1.V1Endpoints.Map(app, options, story);
        WebHosting.MapFallback(app, web);
        return app;
    }

    /// <summary>
    /// Выкатка blue/green на одном порту (Orbit, docs/standards/deploy.md): Server:ReusePort=true — два экземпляра слушают
    /// один порт через SO_REUSEPORT; Server:ShutdownSeconds — сколько старый экземпляр доливает открытые запросы после SIGTERM.
    /// </summary>
    static void ConfigureHotSwap(WebApplicationBuilder builder)
    {
        var shutdown = builder.Configuration.GetValue<int?>("Server:ShutdownSeconds");
        if (shutdown is > 0) builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(shutdown.Value));
        if (!builder.Configuration.GetValue<bool>("Server:ReusePort") || !OperatingSystem.IsLinux()) return;
        builder.WebHost.UseSockets(o => o.CreateBoundListenSocket = endpoint =>
        {
            var socket = endpoint is System.Net.IPEndPoint ip
                ? new System.Net.Sockets.Socket(ip.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                : new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            if (endpoint is System.Net.IPEndPoint { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 }) socket.DualMode = true;
            // SOL_SOCKET = 1, SO_REUSEPORT = 15 (Linux)
            socket.SetRawSocketOption(1, 15, BitConverter.GetBytes(1));
            socket.Bind(endpoint);
            return socket;
        });
    }

    static void MapEndpoints(WebApplication app, GuideOptions options, bool rootInfo)
    {
        // корень — веб-приложение, если задан Server:WebRoot; иначе — справка об API
        if (rootInfo) app.MapGet("/", () => Results.Json(new { name = "NovguGuide AI Guide API", mode = options.Mode.ToString().ToLowerInvariant(), openApi = "/openapi/v1.json" }))
            .ExcludeFromDescription();

        app.MapGet("/health/live", () => Results.Json(new { status = "live" })).WithTags("health").WithSummary("Жив ли процесс");
        app.MapGet("/health/ready", (ProviderSet providers) => Health.Ready(options, providers))
            .WithTags("health").WithSummary("Готовность конфигурации (без внешних и платных вызовов)");

        var api = app.MapGroup("/api/v1");
        api.MapGet("/preferences/schema", () => Results.Json(PreferencesSchema.Build()))
            .WithTags("preferences").WithSummary("Параметры персонализации: типы, варианты, ограничения, значения по умолчанию, русские подписи");

        // v1 (photo, lat, lon → Place[]) и старый вариант (photo[, context]) на одном пути: старый — пока приложение не перешло.
        // Признак v1 — поля lat/lon (старый клиент шлёт координаты только внутри context).
        api.MapPost("/objects/recognize", async (HttpContext http, IFormFile? photo, [FromForm] string? context, [FromForm] string? lat, [FromForm] string? lon, RecognitionService svc, CancellationToken ct) =>
            {
                if (context is null && (lat is not null || lon is not null)) return Results.Json(await V1.V1Endpoints.RecognizeAsync(http, photo, lat, lon, options, svc, ct), GuideJson.Options);
                if (photo is null) throw new GuideValidationException("Нужен файл photo (multipart/form-data).", new Dictionary<string, string[]> { ["photo"] = ["Обязательное поле."] }, 400, "photo_missing");
                if (photo.Length > options.Limits.MaxPhotoBytes)
                    throw new GuideValidationException($"Фото больше {options.Limits.MaxPhotoBytes / 1024 / 1024} МБ.", status: 413, code: "photo_too_large");
                RecognizeContext? ctx = null;
                if (!string.IsNullOrWhiteSpace(context))
                {
                    try { ctx = JsonSerializer.Deserialize<RecognizeContext>(context, GuideJson.Options); }
                    catch (JsonException) { throw new GuideValidationException("Поле context — не JSON нужной структуры.", new Dictionary<string, string[]> { ["context"] = ["Ожидается JSON: {location, accuracyMeters, locale, city}."] }); }
                }
                using var ms = new MemoryStream((int)photo.Length);
                await photo.CopyToAsync(ms, ct);
                return Results.Json(await svc.RecognizeAsync(ms.ToArray(), ctx, ct), GuideJson.Options);
            })
            .DisableAntiforgery()
            .WithTags("objects").WithSummary("Распознать объект по фото и GPS. v1: multipart photo, lat, lon → { status, candidates: Place[] }; старый вариант: photo, context")
            .Produces<V1.RecognizeResultV1>().Produces<RecognitionResult>().ProducesProblem(400).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(503);

        api.MapPost("/objects/search", (SearchRequest req, DiscoveryService svc, CancellationToken ct) => svc.SearchAsync(req, ct))
            .WithTags("objects").WithSummary("Поиск объекта по названию").ProducesProblem(400);
        api.MapPost("/objects/nearby", (NearbyRequest req, DiscoveryService svc, CancellationToken ct) => svc.NearbyAsync(req, ct))
            .WithTags("objects").WithSummary("Объекты рядом с точкой").ProducesProblem(400).ProducesProblem(422);
        api.MapPost("/objects/research", (ResearchRequest req, ObjectService svc, CancellationToken ct) => svc.ResearchAsync(req, ct))
            .WithTags("objects").WithSummary("Факты, источники, события и архивные изображения объекта").ProducesProblem(422).ProducesProblem(502);
        api.MapPost("/objects/card", (CardRequest req, CardService svc, CancellationToken ct) => svc.BuildAsync(req, ct))
            .WithTags("objects").WithSummary("Персональная карточка объекта").ProducesProblem(400).ProducesProblem(422).ProducesProblem(502);
        api.MapPost("/objects/timeline", (TimelineRequest req, ObjectService svc, CancellationToken ct) => svc.TimelineAsync(req, ct))
            .WithTags("objects").WithSummary("Хронология объекта").ProducesProblem(422);
        api.MapPost("/objects/timeline/image", (TimelineImageRequest req, ObjectService svc, CancellationToken ct) => svc.TimelineImageAsync(req, ct))
            .WithTags("objects").WithSummary("Изображение для события: архив или явно помеченная реконструкция").ProducesProblem(422);
        api.MapPost("/routes/generate", (RouteRequest req, RouteService svc, CancellationToken ct) => svc.GenerateAsync(req, ct))
            .WithTags("routes").WithSummary("Пешеходный маршрут по интересам").ProducesProblem(400).ProducesProblem(422);
        api.MapPost("/quizzes/generate", (QuizRequest req, QuizService svc, CancellationToken ct) => svc.GenerateAsync(req, ct))
            .WithTags("quizzes").WithSummary("Тест по изученным материалам").ProducesProblem(400).ProducesProblem(422);
        api.MapFastCard();
    }
}
