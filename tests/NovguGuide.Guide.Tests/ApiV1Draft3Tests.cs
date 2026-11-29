using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Services;
using NovguGuide.Guide.Services.Story;
using NovguGuide.Server.V1;

namespace NovguGuide.Guide.Tests;

/// <summary>Черновик 3 стандарта API v1: progress в потоке /story, метрики и линия маршрута, /routes/suggest + include, museums, хвосты. Без сети.</summary>
public class ApiV1Draft3Tests
{
    static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
    static object Origin => new { lat = Demo.Center.Latitude, lon = Demo.Center.Longitude };

    // ---------------- профиль ----------------

    [Fact]
    public void Profile_MuseumsAccepted_BikeRejected()
    {
        var p = Profile.From(new ProfileV1 { Interests = ["museums"], Transport = "car" });
        Assert.Equal([Interest.Museums], p.Interests);
        Assert.Equal(("museum", "creation"), Profile.StoryTopics(Interest.Museums));
        Assert.Contains("museum", p.ToStory(null).Interests);
        var ex = Assert.Throws<GuideValidationException>(() => Profile.From(new ProfileV1 { Transport = "bike" }));
        Assert.Contains("profile.transport", ex.Errors!.Keys);
        Assert.Equal("Музеи", Profile.InterestLabel(Interest.Museums, "ru"));
        Assert.Equal("Museums", Profile.InterestLabel(Interest.Museums, "en"));
    }

    [Fact]
    public void PlaceInterest_Museums_AndEnglishReasons()
    {
        var museum = new CatalogItem(new ObjectRef { Id = "x:1", Name = "М", Categories = [ObjectCategory.Museum], Location = new GeoPoint(1, 1) });
        Assert.Equal(Interest.Museums, PlaceInterest.Match(museum, [Interest.Museums]));
        Assert.StartsWith("a museum — ", PlaceInterest.Reason(museum, [Interest.Museums], true, "en"));
        Assert.Matches("^(nearby, if you have time|on the way, if time allows)$", PlaceInterest.Reason(museum, [Interest.Architecture], false, "en"));
        Assert.Equal("музей", PlaceInterest.Reason(museum, [Interest.Museums], false));   // о чём экспозиция — только по описанию
        Assert.Equal(Interest.Museums, PlaceInterest.FromKey("museum"));
    }

    [Theory]
    [InlineData("вы выбрали интерес «иконы»", "iconsFrescoes", "ru", "Иконы и фрески")]
    [InlineData("вы выбрали интерес «фрески»", "iconsFrescoes", "en", "Icons and frescoes")]
    [InlineData("вы выбрали интерес «люди»", "historyPeople", "ru", "История и люди")]
    [InlineData("вы выбрали интерес «музеи»", "museums", "ru", "Музеи")]
    [InlineData("вы любите предания", "legends", "ru", "Легенды")]
    [InlineData("вы выбрали подачу «для ребёнка»", "legends", "ru", null)]
    [InlineData("вы уже бывали здесь", "architecture", "ru", null)]
    [InlineData("", "architecture", "ru", null)]
    public void ForYou_IsInterestLabel(string forWhom, string interest, string lang, string? expected) =>
        Assert.Equal(expected, Profile.From(new ProfileV1 { Interests = [interest], Language = lang }).ForYou(forWhom));

    [Fact]
    public async Task Schema_SixInterests_WalkCar()
    {
        await using var app = await GuideTestApp.StartAsync();
        var s = JsonNode.Parse(await app.Client.GetStringAsync("/api/v1/profile/schema?lang=ru"))!;
        var interests = s["fields"]!.Arr().First(f => f["name"].S() == "interests");
        Assert.Equal(["architecture", "historyPeople", "legends", "iconsFrescoes", "viewsPhoto", "museums"], interests["options"].Arr().Select(o => o["value"].S()));
        Assert.Equal("Музеи", interests["options"]![5]!["label"].S());
        var transport = s["fields"]!.Arr().First(f => f["name"].S() == "transport");
        Assert.Equal(["walk", "car"], transport["options"].Arr().Select(o => o["value"].S()));
        Assert.Equal(["Пешком", "Авто"], transport["options"].Arr().Select(o => o["label"].S()));
    }

    // ---------------- маршрут: метрики и линия ----------------

    [Fact]
    public void Route_TotalsLegsAndGeometry()
    {
        var a = new ObjectRef { Id = "osm:way/1", Name = "А", Categories = [ObjectCategory.Temple], Location = new GeoPoint(58.1, 31.1) };
        var b = new ObjectRef { Id = "osm:way/2", Name = "Б", Categories = [ObjectCategory.Museum], Location = new GeoPoint(58.2, 31.2) };
        var c = new ObjectRef { Id = "osm:way/3", Name = "В", Categories = [ObjectCategory.Museum], Location = new GeoPoint(58.3, 31.3) };
        var r = new Route
        {
            Points =
            [
                new RoutePoint { Order = 1, Stop = 1, Object = a, DistanceFromPreviousMeters = 640.4, DurationFromPreviousSeconds = 512, VisitMinutes = 7 },
                new RoutePoint { Order = 2, Stop = 1, Object = b, DistanceFromPreviousMeters = 90, DurationFromPreviousSeconds = 70, VisitMinutes = 6 },
                new RoutePoint { Order = 3, Stop = 2, Object = c, DistanceFromPreviousMeters = 1210, DurationFromPreviousSeconds = 20, VisitMinutes = 10 },
            ],
            Stops =
            [
                new RouteStop { Order = 1, Name = "А и ещё 1", PointIds = ["osm:way/1", "osm:way/2"], VisitMinutes = 13 },
                new RouteStop { Order = 2, Name = "В", PointIds = ["osm:way/3"], VisitMinutes = 10 },
            ],
            TotalDistanceMeters = 1940.4, EstimatedTotalMinutes = 33,
            Geometry = new GeoJsonLineString { Coordinates = [[31.123456789, 58.1], [31.123456789, 58.1], [31.2, 58.2]] },
        };
        var v = V1Map.Route(r, "ru");
        var json = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(v, GuideJson.Options))!.AsObject();
        Assert.Equal(["stops", "returnMinutes", "returnMeters", "walkMinutes", "visitMinutes", "totalMinutes", "totalMeters", "geometry", "message", "warnings"], json.Select(kv => kv.Key));
        // дорога 9 + 1 (переход внутри остановки) + 1 = 11, осмотр 7 + 6 + 10 = 23: итог — сумма видимого
        Assert.Equal((11, 23, 34), (json["walkMinutes"]!.GetValue<int>(), json["visitMinutes"]!.GetValue<int>(), json["totalMinutes"]!.GetValue<int>()));
        Assert.Equal(1940, json["totalMeters"]!.GetValue<int>());
        // [lat, lon], повтор подряд убран, 5 знаков
        Assert.Equal("[[58.1,31.12346],[58.2,31.2]]", json["geometry"]!.ToJsonString());
        var stop1 = json["stops"]![0]!;
        Assert.Equal(["order", "name", "visitMinutes", "legMinutes", "legMeters", "walkMinutes", "walkMeters", "totalMinutes", "places", "points"], stop1.AsObject().Select(kv => kv.Key));
        Assert.Equal((1, 90, 6), (stop1["places"]![1]!["walkMinutes"]!.GetValue<int>(), stop1["places"]![1]!["walkMeters"]!.GetValue<int>(), stop1["places"]![1]!["visitMinutes"]!.GetValue<int>()));
        Assert.Equal(9 + 1 + 13, stop1["totalMinutes"]!.GetValue<int>());
        Assert.Equal((9, 640), (stop1["legMinutes"]!.GetValue<int>(), stop1["legMeters"]!.GetValue<int>()));
        // короткое плечо — не 0 мин
        Assert.Equal((1, 1210), (v.Stops[1].LegMinutes, v.Stops[1].LegMeters));
    }

    [Fact]
    public void Route_NoRouting_NullMetrics()
    {
        var a = new ObjectRef { Id = "osm:way/1", Name = "А", Location = new GeoPoint(1, 2) };
        var v = V1Map.Route(new Route { Points = [new RoutePoint { Order = 1, Stop = 1, Object = a }], Stops = [new RouteStop { Order = 1, Name = "А", PointIds = ["osm:way/1"] }] }, "ru");
        Assert.Null(v.Geometry);
        Assert.Null(v.TotalMeters);
        Assert.Null(v.Stops[0].LegMinutes);
    }

    [Fact]
    public async Task Routes_HaveMetrics_AndInclude_UsesExactlyPicked()
    {
        await using var app = await GuideTestApp.StartAsync();
        var profile = new { interests = new[] { "architecture" }, timeBudgetMinutes = 120 };
        var (s, b) = await app.PostAsync("/api/v1/routes", new { origin = Origin, profile });
        Assert.True(s == HttpStatusCode.OK, b?.ToJsonString());
        Assert.True(b!["totalMinutes"]!.GetValue<int>() > 0);
        Assert.True(b["totalMeters"]!.GetValue<int>() > 0);
        Assert.NotNull(b["stops"]![0]!["legMinutes"]);

        var (s1, sug) = await app.PostAsync("/api/v1/routes/suggest", new { origin = Origin, profile });
        Assert.True(s1 == HttpStatusCode.OK, sug?.ToJsonString());
        var pts = sug!["points"].Arr().ToList();
        Assert.InRange(pts.Count, 2, 15);
        Assert.Equal(["place", "level", "reason", "see", "visitMinutes", "preselected", "required"], pts[0].AsObject().Select(kv => kv.Key));
        Assert.Equal(["points", "estimate", "message", "warnings"], sug.AsObject().Select(kv => kv.Key));
        // отмеченные — первыми, и это ровно маршрут под бюджет
        var pre = pts.TakeWhile(p => p["preselected"]!.GetValue<bool>()).Select(p => p["place"]!["id"].S()).ToList();
        Assert.NotEmpty(pre);
        Assert.Equal(pre.Count, pts.Count(p => p["preselected"]!.GetValue<bool>()));
        Assert.Equal(pre.Order(), b["stops"].Arr().SelectMany(st => st["points"].Arr()).Select(p => p["place"]!["id"].S()).Order());
        Assert.All(pts, p => Assert.InRange(p["level"]!.GetValue<int>(), 1, 3));
        Assert.All(pts, p => Assert.True(p["visitMinutes"]!.GetValue<int>() >= 3));
        Assert.Equal("", pts[0]["see"].S());   // mock: в сеть за описанием не ходим

        // шаг 2: ровно по выбранным точкам
        var picked = pts.Select(p => p["place"]!["id"].S()).TakeLast(2).ToArray();
        var (s2, r2) = await app.PostAsync("/api/v1/routes", new { origin = Origin, profile, include = picked });
        Assert.True(s2 == HttpStatusCode.OK, r2?.ToJsonString());
        Assert.Equal(picked.Order(), r2!["stops"].Arr().SelectMany(st => st["points"].Arr()).Select(p => p["place"]!["id"].S()).Order());

        // неизвестный ID — предупреждение, не ошибка; слишком много — 400
        var (s3, r3) = await app.PostAsync("/api/v1/routes", new { origin = Origin, profile, include = new[] { picked[0], "osm:node/1" } });
        Assert.Equal(HttpStatusCode.OK, s3);
        Assert.Contains(r3!["warnings"].Strings(), w => w.Contains("osm:node/1"));
        var (s4, r4) = await app.PostAsync("/api/v1/routes", new { origin = Origin, profile, include = Enumerable.Range(1, 41).Select(i => $"osm:node/{i}").ToArray() });
        Assert.Equal(HttpStatusCode.BadRequest, s4);
        Assert.Equal("bad_request", r4!["code"].S());
    }

    [Fact]
    public async Task Suggest_EnglishReasons_AndBadOrigin()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, b) = await app.PostAsync("/api/v1/routes/suggest", new { origin = Origin, profile = new { interests = new[] { "architecture" }, language = "en" } });
        Assert.True(s == HttpStatusCode.OK, b?.ToJsonString());
        Assert.All(b!["points"].Arr(), p => Assert.DoesNotMatch("[а-яё]", p["reason"].S()));
        var (s2, b2) = await app.PostAsync("/api/v1/routes/suggest", new { profile = new { } });
        Assert.Equal(HttpStatusCode.BadRequest, s2);
        Assert.Equal(["code", "message", "traceId"], b2!.AsObject().Select(kv => kv.Key));
    }

    // ---------------- рассказ: карта и seen ----------------

    [Fact]
    public void StoryMap_SkipsSeen_Renumbers()
    {
        var r = new StoryResult
        {
            Steps = [new StoryStep { Id = "s1", Block = "inside", Title = "Внутри", Text = "Т.", ForWhom = "вы выбрали интерес «иконы»" }],
            Routes = [new StoryRoute { Title = "Куда дальше", Points =
            [
                new StoryRoutePoint { Name = "А", Kind = "храм", CatalogId = "osm:way/1", OnRoute = true, Order = 1 },
                new StoryRoutePoint { Name = "Б", Kind = "храм", CatalogId = "osm:way/2", OnRoute = true, Order = 2 },
                new StoryRoutePoint { Name = "В", Kind = "музей", CatalogId = "osm:way/3" },
            ] }],
        };
        var obj = new StoryObject { Id = "wd:Q1", Name = "Х" };
        var profile = Profile.From(new ProfileV1 { Interests = ["iconsFrescoes"] });
        var v = V1Map.Story(r, obj, "wd:Q1", "ru", profile, new HashSet<string> { "osm:way/1" });
        Assert.Equal(["osm:way/2", "osm:way/3"], v.Map!.Points.Select(p => p.Place.Id));
        Assert.Equal(1, v.Map.Points[0].Order);
        Assert.Equal("Иконы и фрески", v.Blocks[0].ForYou);
        // всё видено — карта остаётся как есть, а не пустеет
        var all = V1Map.Story(r, obj, "wd:Q1", "ru", profile, new HashSet<string> { "osm:way/1", "osm:way/2", "osm:way/3" });
        Assert.Equal(3, all.Map!.Points.Count);
    }

    // ---------------- поток /story ----------------

    static StoryResult Partial(bool photos) => new()
    {
        Steps =
        [
            new StoryStep { Id = "s1", Block = "history", Title = "История", Form = "text", Text = "Текст [1].", ForWhom = "вы выбрали интерес «архитектура»",
                Media = photos ? [new StoryMedia { Url = "https://img.invalid/1.jpg", Match = "verified" }] : null },
            new StoryStep { Id = "s2", Block = "legends", Title = "Легенды", Form = "text", Text = "Предание [1]." },
        ],
        Fragments = [new StoryFragment(1, "https://src.invalid/1", "Источник", "текст")],
    };

    static Task<GuideTestApp> StreamApp(Func<StoryBuildCall, Task<StoryResult>> builder) => GuideTestApp.StartAsync(
        new Dictionary<string, string?> { ["Guide:Story:ApiKey"] = "test-not-a-key", ["Guide:Story:PulseSeconds"] = "0.02" },
        (services, guide) =>
        {
            services.RemoveAll<StoryEngine>();
            services.AddSingleton(sp => new StoryEngine(sp.GetRequiredService<StoryServerOptions>(), guide, sp.GetRequiredService<NovguGuide.Server.ProviderSet>().Catalog,
                NullLogger<StoryEngine>.Instance, builder));
        });

    static async Task<List<JsonNode>> StreamAsync(GuideTestApp app, object body)
    {
        using var resp = await app.Client.PostAsync("/api/v1/story?stream=true", new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.StartsWith("application/x-ndjson", resp.Content.Headers.ContentType!.ToString());
        var text = await resp.Content.ReadAsStringAsync();
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
    }

    [Fact]
    public async Task Stream_ProgressObjectBlocksMapDone_InOrder()
    {
        await using var app = await StreamApp(async call =>
        {
            foreach (var st in new[] { "search", "read", "write" }) await call.OnStage!(st);
            await Task.Delay(200, call.Ct);   // модель «пишет» — идёт пульс
            await call.OnStage!("check");
            await call.OnChecked!(Partial(photos: false));
            await call.OnStage!("photos");
            var full = Partial(photos: true);
            await call.OnBlocks!(full);
            await call.OnStage!("map");
            full.Routes = [new StoryRoute { Title = "Куда дальше", Points = [new StoryRoutePoint { Name = "А", Kind = "храм", CatalogId = "osm:way/1", OnRoute = true, Order = 1 }] }];
            return full;
        });
        var lines = await StreamAsync(app, new { objectId = "demo:sofia", profile = new { interests = new[] { "architecture" } } });
        var types = lines.Select(l => l["type"].S()).ToList();

        Assert.Equal("progress", types[0]);
        Assert.Equal("object", types[1]);
        Assert.Equal("Софийский собор", lines[1]["object"]!["name"].S());
        Assert.Equal(["map", "done"], types[^2..]);
        Assert.All(types.Skip(2).SkipLast(2), t => Assert.Contains(t, new[] { "progress", "block" }));

        var progress = lines.Where(l => l["type"].S() == "progress").ToList();
        Assert.All(progress, p => Assert.Equal(["type", "stage", "percent", "text"], p.AsObject().Select(kv => kv.Key)));
        var percents = progress.Select(p => p["percent"]!.GetValue<int>()).ToList();
        Assert.Equal(percents.Order(), percents);
        Assert.Equal(percents.Distinct().Count(), percents.Count);
        Assert.All(percents, p => Assert.InRange(p, 0, 100));
        Assert.Equal(["search", "read", "write", "check", "photos", "map"], progress.Select(p => p["stage"].S()).Distinct());
        Assert.True(progress.Count(p => p["stage"].S() == "write") >= 2, "пульс на этапе write");
        Assert.Equal("Ищу источники", progress[0]["text"].S());
        Assert.Equal("Проверяю факты", progress.First(p => p["stage"].S() == "check")["text"].S());

        // блоки: сначала оба текста сразу после проверки (до этапа photos), потом тот же id — с фото
        var blocks = lines.Select((l, i) => (l, i)).Where(x => x.l["type"].S() == "block").ToList();
        var photosAt = lines.FindIndex(l => l["type"].S() == "progress" && l["stage"].S() == "photos");
        Assert.Equal(["history", "legends", "history"], blocks.Select(x => x.l["block"]!["id"].S()));
        Assert.True(blocks[0].i < photosAt && blocks[1].i < photosAt);
        Assert.Empty(blocks[0].l["block"]!["photos"]!.AsArray());
        Assert.Single(blocks[2].l["block"]!["photos"]!.AsArray());
        Assert.Equal("Архитектура", blocks[0].l["block"]!["forYou"].S());

        Assert.Equal("osm:way/1", lines[^2]["map"]!["points"]![0]!["place"]!["id"].S());
        var story = lines[^1]["story"]!;
        Assert.Equal(2, story["blocks"]!.AsArray().Count);
        Assert.Single(story["blocks"]![0]!["photos"]!.AsArray());
    }

    [Fact]
    public async Task Stream_ErrorAfterStart_IsLastLine()
    {
        await using var app = await StreamApp(async call =>
        {
            await call.OnStage!("search");
            throw ProviderException.Unavailable("story-llm", "Модель рассказа сейчас недоступна.");
        });
        var lines = await StreamAsync(app, new { objectId = "demo:sofia" });
        Assert.Equal("progress", lines[0]["type"].S());
        var err = lines[^1];
        Assert.Equal(["type", "code", "message", "traceId"], err.AsObject().Select(kv => kv.Key));
        Assert.Equal("error", err["type"].S());
        Assert.Equal("provider_unavailable", err["code"].S());
        Assert.False(string.IsNullOrEmpty(err["traceId"].S()));
    }

    [Fact]
    public void PlaceDescriber_Short_StripsStressAndParens() =>
        Assert.Equal("Ва\u0301жня".Replace("\u0301", "") + " — историческое здание.", PlaceDescriber.Short("Ва\u0301жня (XVIII век) — историческое здание."));

    [Fact]
    public void ProgressText_En() => Assert.Equal("Checking the facts", StoryProgress.Text("check", "en"));

    // ---------------- один домен, прокси, CORS ----------------

    [Fact]
    public async Task WebRoot_ServesSpaWithFallback_ApiUnaffected()
    {
        var dir = Directory.CreateTempSubdirectory("novgu-web-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "index.html"), "<!doctype html><title>Оттиск</title>");
            Directory.CreateDirectory(Path.Combine(dir.FullName, "assets"));
            File.WriteAllText(Path.Combine(dir.FullName, "assets", "app-1.js"), "console.log(1)");
            await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Server:WebRoot"] = dir.FullName });
            Assert.Contains("Оттиск", await app.Client.GetStringAsync("/"));
            using var deep = await app.Client.GetAsync("/story/osm:way/1");
            Assert.Equal(HttpStatusCode.OK, deep.StatusCode);
            Assert.Contains("Оттиск", await deep.Content.ReadAsStringAsync());
            using var js = await app.Client.GetAsync("/assets/app-1.js");
            Assert.Equal(HttpStatusCode.OK, js.StatusCode);
            Assert.Contains("immutable", js.Headers.CacheControl!.ToString());
            using var missing = await app.Client.GetAsync("/assets/none.js");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            // API и health — как раньше; неизвестный путь API — 404 в формате v1, а не index.html
            Assert.Equal("degraded", JsonNode.Parse(await app.Client.GetStringAsync("/health"))!["status"].S());
            using var unknown = await app.Client.GetAsync("/api/v1/nothing");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal(["code", "message", "traceId"], (await Http.ReadAsync(unknown))!.AsObject().Select(kv => kv.Key));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task NoWebRoot_RootIsApiInfo()
    {
        await using var app = await GuideTestApp.StartAsync();
        Assert.Contains("openApi", await app.Client.GetStringAsync("/"));
    }

    [Fact]
    public async Task ForwardedFor_TrustedOnlyFromProxy()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Server:TrustedProxies:0"] = "10.10.10.3" });
        var opts = app.App.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>().Value;
        Assert.Contains(IPAddress.Parse("10.10.10.3"), opts.KnownProxies);
        Assert.Contains(IPAddress.Parse("10.10.10.3").MapToIPv6(), opts.KnownProxies);
        Assert.DoesNotContain(IPAddress.Loopback, opts.KnownProxies);
        Assert.Empty(opts.KnownIPNetworks);
        Assert.Equal(1, opts.ForwardLimit);

        // middleware: от прокси адрес клиента берётся из X-Forwarded-For, от кого-то ещё — нет
        static async Task<string?> Run(Microsoft.AspNetCore.Builder.ForwardedHeadersOptions o, string remote)
        {
            var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
            ctx.Request.Scheme = "http";
            ctx.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
            ctx.Request.Headers["X-Forwarded-Proto"] = "https";
            var mw = new Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Microsoft.Extensions.Options.Options.Create(o));
            await mw.Invoke(ctx);
            return ctx.Connection.RemoteIpAddress?.ToString() + "|" + ctx.Request.Scheme;
        }
        Assert.Equal("203.0.113.7|https", await Run(opts, "10.10.10.3"));
        Assert.Equal("203.0.113.7|https", await Run(opts, "::ffff:10.10.10.3"));
        Assert.Equal("10.10.10.9|http", await Run(opts, "10.10.10.9"));
    }

    [Fact]
    public async Task Cors_OnlyInDevelopment()
    {
        await using var app = await GuideTestApp.StartAsync();
        using var req = new HttpRequestMessage(HttpMethod.Options, "/api/v1/routes");
        req.Headers.Add("Origin", "http://localhost:5173");
        req.Headers.Add("Access-Control-Request-Method", "POST");
        using var resp = await app.Client.SendAsync(req);
        Assert.False(resp.Headers.Contains("Access-Control-Allow-Origin"));
    }
}
