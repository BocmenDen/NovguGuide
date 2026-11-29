using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services;

namespace NovguGuide.Server.V1;

/// <summary>Метка эндпоинта стандарта v1: ошибки пишутся как <c>{ code, message, traceId }</c>.</summary>
public sealed class V1Endpoint;

/// <summary>Свой потолок времени запроса (рассказ дольше обычного запроса).</summary>
public sealed record LongRequest(int Seconds);

public static class V1Endpoints
{
    public const string ItemKey = "novguguide.v1";

    public static bool IsV1(HttpContext ctx) => ctx.Items.ContainsKey(ItemKey) || ctx.GetEndpoint()?.Metadata.GetMetadata<V1Endpoint>() is not null;

    /// <summary>Коды ошибок стандарта (§1): bad_request · object_not_found · rate_limited · provider_not_configured · timeout.</summary>
    public static (int Status, string Code) Code(int status, string code) => (status, code) switch
    {
        (404, _) => (404, "object_not_found"),
        (429, _) => (429, "rate_limited"),
        (503, "provider_not_configured") => (503, "provider_not_configured"),
        (503, _) => (503, "provider_unavailable"),
        (504, _) => (504, "timeout"),
        (502, _) => (502, "provider_unavailable"),
        ( >= 400 and < 500, _) => (status, "bad_request"),
        _ => (500, "internal_error"),
    };

    public static void Map(WebApplication app, GuideOptions options, StoryServerOptions story)
    {
        app.MapGet("/health", (ProviderSet p, StoryEngine engine, ProxyHealth proxy) => Results.Json(HealthBody(options, p, engine, proxy)))
            .WithMetadata(new V1Endpoint()).WithTags("v1").WithSummary("Жив ли сервер и готовы ли источники (без сетевых и платных вызовов)");

        NovguGuide.Guide.Services.PlaceNames.City = story.City;
        var v1 = app.MapGroup("/api/v1").WithTags("v1");
        // language=en: ответ без русских кусков (имена, адреса, подписи фото, источники) — один проход по JSON
        v1.AddEndpointFilter(async (c, next) => { var r = await next(c); return V1Lang.IsEn ? EnglishPass.Apply(r) : r; });

        v1.MapGet("/profile/schema", (string? lang) => Results.Json(ProfileSchema(lang == "en" ? "en" : "ru")))
            .WithMetadata(new V1Endpoint()).WithSummary("Поля профиля с вариантами и подписями для экранов");

        v1.MapGet("/objects", async (string? query, string? lat, string? lon, int? radius, int? limit, string? lang, string? bbox, DiscoveryService svc, ProviderSet providers, PlacePhotos photos, CancellationToken ct) =>
            {
                V1Lang.Set(lang);
                if (!string.IsNullOrWhiteSpace(bbox)) return await ByBoxAsync(bbox, limit, query, lat, lon, radius, providers, photos, ct);
                var at = Point(lat, lon, "lat", "lon", required: false);
                var n = Math.Clamp(limit ?? 10, 1, InputLimits.MaxSearchLimit);
                var r = radius ?? NearbyPlaces.DefaultRadius;
                if (r is < NearbyPlaces.MinRadius or > NearbyPlaces.MaxRadius)
                    throw new GuideValidationException("radius вне диапазона.", new Dictionary<string, string[]> { ["radius"] = [$"От {NearbyPlaces.MinRadius} до {NearbyPlaces.MaxRadius} м."] });
                List<ObjectRef> found;
                if (!string.IsNullOrWhiteSpace(query))
                    found = (await svc.SearchAsync(new SearchRequest { Query = query.Trim(), Location = at, City = at is null ? story.City : null, Limit = n }, ct)).Items;
                else if (at is not null)
                {
                    // весь круг из каталога (город — из памяти), дальше отсев мелочи и порядок по значимости
                    var items = await providers.Catalog.NearbyAsync(at, r, 400, ct);
                    found = NearbyPlaces.Rank(items, at, r, n).Select(c => c.Object.Plain()).ToList();
                }
                else throw new GuideValidationException("Нужен query или lat и lon.", new Dictionary<string, string[]> { ["query"] = ["Название или координаты."] });
                await photos.FillAsync(found, PhotoWaitSeconds, ct);
                return new ObjectsResultV1 { Objects = found.Select(o => V1Map.Place(o, V1Lang.Current)).ToList() };
            })
            .WithMetadata(new V1Endpoint()).WithSummary("Поиск по названию и/или рядом с точкой (radius 100–5000 м): без мелочи, сначала значимые, с фото").Produces<ObjectsResultV1>();

        v1.MapPost("/story", async (HttpContext http, StoryRequestV1 req, bool? stream, StoryEngine engine, CancellationToken ct) =>
            {
                if (stream != true) return Results.Json(await engine.BuildAsync(req, null, ct), GuideJson.Options);
                await StreamAsync(http, req, engine, ct);
                return Results.Empty;
            })
            .WithMetadata(new V1Endpoint(), new LongRequest(story.TimeoutSeconds + 30))
            .WithSummary("Рассказ об объекте по профилю + карта «Куда дальше»; ?stream=true — NDJSON: progress… → object → (progress|block)… → map → done | error").Produces<StoryV1>();

        v1.MapPost("/routes/suggest", async (RouteSuggestRequestV1 req, RouteService svc, PlaceDescriber describer, PlacePhotos photos, ProviderSet providers, CancellationToken ct) =>
            {
                var profile = Profile.From(req.Profile);
                var origin = Origin(req.Origin);
                var must = (req.MustInclude ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct().ToList();
                if (must.Count > MaxInclude || must.Any(x => x.Length > 64))
                    throw new GuideValidationException($"mustInclude — не больше {MaxInclude} ID объектов.", new Dictionary<string, string[]> { ["mustInclude"] = [$"До {MaxInclude} ID."] });
                var constraints = must.Count == 0 ? null : new RouteConstraints { MustVisitObjectIds = must };
                var s = await svc.SuggestAsync(new RouteRequest { Origin = origin, Preferences = profile.ToPreferences(), History = Seen(req.Seen), Constraints = constraints }, ct, MaxSuggest);
                var see = await describer.DescribeFastAsync(s.Points.Select(p => p.Object).ToList(), profile.Language, DescribeWaitSeconds, ct);
                // причина по данным: росписи, предания, вид — только если о них говорит описание места
                var interests = profile.ToPreferences().Interests;
                foreach (var p in s.Points)
                {
                    var t = PlaceInterest.Reason(new CatalogItem(p.Object), interests, p.InterestLevel == 3, profile.Language, see.GetValueOrDefault(p.Object.Id));
                    p.Reason = char.ToUpperInvariant(t[0]) + t[1..] + ".";
                }
                var result = V1Map.Suggest(s, profile.Language, see);
                await photos.FillPlacesAsync(result.Points.Select(p => p.Place), providers.Catalog, PhotoWaitSeconds, ct);
                // рядом мало — другие районы старта
                if (s.SparseHere)
                {
                    var starts = await svc.StartsAsync(new RouteRequest { Origin = origin, Preferences = profile.ToPreferences(), History = Seen(req.Seen) }, ct, excludeNearMeters: 600);
                    if (starts.Count > 0) result.Starts = V1Map.Starts(starts);
                }
                return result;
            })
            .WithMetadata(new V1Endpoint()).WithSummary("Маршрут, шаг 1: 8–15 мест по интересам; preselected — те, что влезают в timeBudgetMinutes").Produces<RouteSuggestV1>();

        v1.MapPost("/routes/starts", async (StartsRequestV1 req, RouteService svc, CancellationToken ct) =>
            {
                var profile = Profile.From(req.Profile);
                var starts = await svc.StartsAsync(new RouteRequest { Origin = Origin(req.Origin), Preferences = profile.ToPreferences(), History = Seen(req.Seen) }, ct);
                return new StartsV1 { Starts = V1Map.Starts(starts) };
            })
            .WithMetadata(new V1Endpoint()).WithSummary("Откуда начать: 1–3 района с самым большим числом ценных мест в ~800 м (значимость × интерес, без виденного)").Produces<StartsV1>();

        v1.MapPost("/routes", async (RouteRequestV1 req, RouteService svc, PlacePhotos photos, ProviderSet providers, CancellationToken ct) =>
            {
                var profile = Profile.From(req.Profile);
                var origin = Origin(req.Origin);
                var include = (req.Include ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct().ToList();
                if (include.Count > MaxInclude || include.Any(x => x.Length > 64))
                    throw new GuideValidationException($"include — не больше {MaxInclude} ID объектов.", new Dictionary<string, string[]> { ["include"] = [$"До {MaxInclude} ID из /routes/suggest."] });
                var constraints = include.Count == 0 ? null : new RouteConstraints { MustVisitObjectIds = include, OnlyMustVisit = true };
                var route = await svc.GenerateAsync(new RouteRequest { Origin = origin, Preferences = profile.ToPreferences(), History = Seen(req.Seen), Constraints = constraints }, ct);
                var result = V1Map.Route(route, profile.Language);
                await photos.FillPlacesAsync(result.Stops.SelectMany(st => st.Points).Select(p => p.Place), providers.Catalog, PhotoWaitSeconds, ct);
                return result;
            })
            .WithMetadata(new V1Endpoint()).WithSummary("Маршрут по интересам и времени; include — ровно по выбранным точкам в оптимальном порядке").Produces<RouteV1>();
    }

    public const int MaxSuggest = 15;
    /// <summary>Сколько /objects ждёт фото из сети (остальные догрузятся в фоне к следующему запросу), с.</summary>
    public const double PhotoWaitSeconds = 3;
    public const int MaxInclude = 40;
    /// <summary>Сколько /routes/suggest ждёт описания «что увидите» из сети, с (остальное — к следующему запросу).</summary>
    public const double DescribeWaitSeconds = 1.0;

    /// <summary>Максимальная диагональ области карты, м: больше — это уже не «видимая область».</summary>
    public const int MaxBoxDiagonal = 12000;

    /// <summary>GET /objects?bbox=s,w,n,e: значимые места видимой области карты (мелочь отсеяна), из каталога города в памяти.</summary>
    static async Task<ObjectsResultV1> ByBoxAsync(string bbox, int? limit, string? query, string? lat, string? lon, int? radius, ProviderSet providers, PlacePhotos photos, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(query) || !string.IsNullOrWhiteSpace(lat) || !string.IsNullOrWhiteSpace(lon) || radius is not null)
            throw new GuideValidationException("bbox не сочетается с query, lat, lon, radius.", new Dictionary<string, string[]> { ["bbox"] = ["Либо bbox, либо query/lat/lon/radius."] });
        var parts = bbox.Split(',', StringSplitOptions.TrimEntries);
        var nums = new double[4];
        if (parts.Length != 4 || parts.Where((p, i) => !double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out nums[i])).Any())
            throw new GuideValidationException("bbox — четыре числа через запятую: юг,запад,север,восток.", new Dictionary<string, string[]> { ["bbox"] = ["Например 58.51,31.26,58.53,31.29."] });
        var (s, w, n, e) = (nums[0], nums[1], nums[2], nums[3]);
        Check(new GeoPoint(s, w), "bbox"); Check(new GeoPoint(n, e), "bbox");
        if (s >= n || w >= e)
            throw new GuideValidationException("bbox: юг меньше севера, запад меньше востока.", new Dictionary<string, string[]> { ["bbox"] = ["Порядок: юг,запад,север,восток."] });
        var diagonal = Geo.DistanceMeters(new GeoPoint(s, w), new GeoPoint(n, e));
        if (diagonal > MaxBoxDiagonal)
            throw new GuideValidationException("bbox слишком большой.", new Dictionary<string, string[]> { ["bbox"] = [$"Диагональ не больше {MaxBoxDiagonal / 1000} км."] });
        var count = Math.Clamp(limit ?? 50, 1, 100);
        var center = new GeoPoint((s + n) / 2, (w + e) / 2);
        var items = await providers.Catalog.NearbyAsync(center, (int)Math.Ceiling(diagonal / 2) + 50, 600, ct);
        var found = NearbyPlaces.RankBox(items, s, w, n, e, count).Select(c => c.Object.Plain()).ToList();
        await photos.FillAsync(found, 0.5, ct);   // что в кэше — есть, остальное догрузится к следующему запросу: карта не ждёт сеть
        return new ObjectsResultV1 { Objects = found.Select(o => V1Map.Place(o, V1Lang.Current)).ToList() };
    }

    static GeoPoint Origin(LatLonV1? o) => o?.Lat is double la && o.Lon is double lo
        ? Check(new GeoPoint(la, lo), "origin")
        : throw new GuideValidationException("Нужна точка старта origin {lat, lon}.", new Dictionary<string, string[]> { ["origin"] = ["Обязательное поле."] });

    static History Seen(SeenV1? seen) => new()
    {
        ViewedObjects = (seen?.ObjectIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Take(InputLimits.MaxViewedObjects)
            .Select(id => new ViewedObject { ObjectId = id, ViewedAt = DateTimeOffset.UtcNow }).ToList(),
    };

    /// <summary>POST /objects/recognize, вариант v1: multipart photo, lat, lon → { status, candidates: Place[] }.</summary>
    public static async Task<RecognizeResultV1> RecognizeAsync(HttpContext http, IFormFile? photo, string? lat, string? lon, GuideOptions options, RecognitionService svc, CancellationToken ct)
    {
        http.Items[ItemKey] = true;
        if (photo is null) throw new GuideValidationException("Нужен файл photo (multipart/form-data).", new Dictionary<string, string[]> { ["photo"] = ["Обязательное поле."] });
        if (photo.Length > options.Limits.MaxPhotoBytes) throw new GuideValidationException($"Фото больше {options.Limits.MaxPhotoBytes / 1024 / 1024} МБ.", status: 413, code: "photo_too_large");
        var at = Point(lat, lon, "lat", "lon", required: false);
        using var ms = new MemoryStream((int)photo.Length);
        await photo.CopyToAsync(ms, ct);
        var r = await svc.RecognizeAsync(ms.ToArray(), new RecognizeContext { Location = at, Locale = "ru" }, ct);
        return new RecognizeResultV1 { Status = V1Map.RecognitionStatus(r.Status), Candidates = r.Candidates.Select(c => V1Map.Place(c.Plain(), "ru")).ToList() };
    }

    static GeoPoint? Point(string? lat, string? lon, string latName, string lonName, bool required)
    {
        if (string.IsNullOrWhiteSpace(lat) && string.IsNullOrWhiteSpace(lon))
            return required ? throw new GuideValidationException("Нужны lat и lon.") : null;
        if (!double.TryParse(lat, NumberStyles.Float, CultureInfo.InvariantCulture, out var la) || !double.TryParse(lon, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo))
            throw new GuideValidationException("lat и lon — числа с точкой.", new Dictionary<string, string[]> { [latName] = ["Например 58.5215."], [lonName] = ["Например 31.2755."] });
        return Check(new GeoPoint(la, lo), latName);
    }

    static GeoPoint Check(GeoPoint p, string field) => p.Latitude is >= -90 and <= 90 && p.Longitude is >= -180 and <= 180
        ? p : throw new GuideValidationException("Координаты вне диапазона.", new Dictionary<string, string[]> { [field] = ["lat −90…90, lon −180…180."] });

    static async Task StreamAsync(HttpContext http, StoryRequestV1 req, StoryEngine engine, CancellationToken ct)
    {
        var res = http.Response;
        var started = false;
        var gate = new SemaphoreSlim(1, 1);
        var english = new EnglishPass();
        async Task Write(object line)
        {
            await gate.WaitAsync(ct);
            try { await WriteLine(line); } finally { gate.Release(); }
        }
        async Task WriteLine(object line)
        {
            if (!started)
            {
                res.StatusCode = 200;
                res.ContentType = "application/x-ndjson; charset=utf-8";
                res.Headers.CacheControl = "no-cache";
                res.Headers["X-Accel-Buffering"] = "no";
                started = true;
            }
            var json = V1Lang.IsEn ? english.Fix(JsonSerializer.SerializeToNode(line, GuideJson.Options))!.ToJsonString(GuideJson.Options) : JsonSerializer.Serialize(line, GuideJson.Options);
            await res.WriteAsync(json + "\n", ct);
            await res.Body.FlushAsync(ct);
        }
        try
        {
            await engine.BuildAsync(req, (type, fields) =>
            {
                var line = new Dictionary<string, object?> { ["type"] = type };
                foreach (var kv in fields) line[kv.Key] = kv.Value;
                return Write(line);
            }, ct);
        }
        catch (GuideException ex) when (started)
        {
            // поток уже начат: ошибка — последней строкой того же вида, что и обычная ошибка v1
            var (_, code) = Code(ex.Status, ex.Code);
            await Write(new Dictionary<string, object> { ["type"] = "error", ["code"] = code, ["message"] = ex.Message, ["traceId"] = System.Diagnostics.Activity.Current?.Id ?? http.TraceIdentifier });
        }
        catch (Exception ex) when (started && ex is not OperationCanceledException)
        {
            await Write(new Dictionary<string, object> { ["type"] = "error", ["code"] = "internal_error", ["message"] = "Внутренняя ошибка сервера.", ["traceId"] = System.Diagnostics.Activity.Current?.Id ?? http.TraceIdentifier });
            throw;
        }
    }

    static object HealthBody(GuideOptions o, ProviderSet p, StoryEngine engine, ProxyHealth proxy)
    {
        var checks = new List<object>();
        void Add(string name, bool ok, string detail) => checks.Add(new { name, status = ok ? "ok" : "unavailable", detail });
        var mock = o.Mode == GuideMode.Mock;
        Add("catalog", true, mock ? "mock: демо-данные" : p.Catalog.Name);
        Add("routing", p.Routing is not null, p.Routing?.Name ?? "не подключён: время в пути — приблизительно");
        Add("storyLlm", engine.IsConfigured && !mock, engine.IsConfigured ? (mock ? "в режиме mock рассказ не строится" : "модель рассказа настроена") : "нет ключа модели рассказа: /story вернёт 503");
        Add("search", engine.SearchConfigured, engine.SearchConfigured ? "поиск источников настроен" : "нет ключа поиска: только Википедия");
        Add("recognition", p.Visual.Any(v => !v.IsPaid || o.Yandex.AllowPaidRequests), p.Visual.Count == 0 ? "нет провайдера распознавания: /objects/recognize вернёт 503" : $"провайдеров: {p.Visual.Count}");
        var (proxyOk, proxyDetail) = proxy.Status();
        Add("proxy", proxyOk, proxyDetail);
        var core = engine.IsConfigured && !mock;
        return new { status = core ? "ok" : "degraded", checks };
    }

    static readonly Dictionary<string, (string Ru, string En)> Labels = new()
    {
        ["interests"] = ("Что интереснее", "What interests you"),
        ["architecture"] = ("Архитектура", "Architecture"), ["historyPeople"] = ("История и люди", "History and people"),
        ["legends"] = ("Легенды", "Legends"), ["iconsFrescoes"] = ("Иконы и фрески", "Icons and frescoes"), ["viewsPhoto"] = ("Виды и фото", "Views and photos"),
        ["style"] = ("Подача", "Style"),
        ["basic"] = ("Базовый", "Basic"), ["guide"] = ("Экскурсовод", "Tour guide"), ["kids"] = ("Для ребёнка", "For a child"),
        ["art"] = ("Ценитель искусства", "Art lover"), ["chronicle"] = ("Летописец", "Chronicler"),
        ["depth"] = ("Подробность", "Depth"),
        ["short"] = ("Коротко", "Short"), ["medium"] = ("Средне", "Medium"), ["detailed"] = ("Подробно", "Detailed"),
        ["withChild"] = ("Я с ребёнком", "I'm with a child"),
        ["transport"] = ("Как передвигаетесь", "Getting around"),
        ["museums"] = ("Музеи", "Museums"),
        ["walk"] = ("Пешком", "On foot"), ["car"] = ("Авто", "Car"),
        ["timeBudgetMinutes"] = ("Сколько времени", "How much time"),
        ["language"] = ("Язык", "Language"), ["ru"] = ("Русский", "Russian"), ["en"] = ("English", "English"),
    };

    /// <summary>Подпись значения профиля (как в /profile/schema).</summary>
    public static string Label(string key, string lang) => Labels.TryGetValue(key, out var l) ? (lang == "en" ? l.En : l.Ru) : key;

    static object ProfileSchema(string lang)
    {
        string L(string k) => Labels.TryGetValue(k, out var l) ? (lang == "en" ? l.En : l.Ru) : k;
        object Options(string[] values) => values.Select(v => new { value = v, label = L(v) }).ToArray();
        return new
        {
            fields = new object[]
            {
                new { name = "interests", label = L("interests"), type = "multiSelect", min = 0, max = 2, @default = Array.Empty<string>(), options = Options(Profile.InterestKeys) },
                new { name = "style", label = L("style"), type = "select", @default = "guide", options = Options(Profile.Styles) },
                new { name = "depth", label = L("depth"), type = "select", @default = "medium", options = Options(Profile.Depths) },
                new { name = "withChild", label = L("withChild"), type = "boolean", @default = false },
                new { name = "transport", label = L("transport"), type = "select", @default = "walk", options = Options(Profile.Transports) },
                new { name = "timeBudgetMinutes", label = L("timeBudgetMinutes"), type = "integer", min = 15, max = 600, @default = 60, presets = new[] { 30, 60, 120, 240 } },
                new { name = "language", label = L("language"), type = "select", @default = "ru", options = Options(Profile.Languages) },
            },
            seen = new { objectIds = "ID уже виденных объектов", factIds = "ID уже показанных фактов" },
        };
    }
}
