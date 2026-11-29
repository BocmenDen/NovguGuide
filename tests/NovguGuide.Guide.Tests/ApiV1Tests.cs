using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Services.Story;
using NovguGuide.Server.V1;

namespace NovguGuide.Guide.Tests;

/// <summary>API v1 (docs/aiguide/API_STANDARD.md): разбор часов, профиль, схема ответа, эндпоинты. Без сети и ключей.</summary>
public class HoursWeekTests
{
    [Fact]
    public void Osm_DaysRangesAndNthException()
    {
        var r = HoursWeek.FromOsm("Tu-Su 10:00-18:00; Th 13:00-21:00; We[-1] off")!;
        Assert.Null(r.Week["mon"]);
        Assert.Equal([new TimeSpanV1("10:00", "18:00")], r.Week["tue"]!);
        Assert.Equal([new TimeSpanV1("13:00", "21:00")], r.Week["thu"]!);
        Assert.Equal([new TimeSpanV1("10:00", "18:00")], r.Week["sun"]!);
        Assert.Equal(["последняя среда месяца — выходной"], r.Exceptions);
        Assert.Equal(["last Wednesday of the month — closed"], HoursWeek.FromOsm("Tu-Su 10:00-18:00; We[-1] off", "en")!.Exceptions);
    }

    [Fact]
    public void Osm_LunchOffDaysAllDayAndWrap()
    {
        var r = HoursWeek.FromOsm("Mo-Fr 09:00-13:00,14:00-18:00; Sa,Su off")!;
        Assert.Equal(2, r.Week["mon"]!.Count);
        Assert.Empty(r.Week["sat"]!);
        Assert.Empty(r.Week["sun"]!);
        Assert.All(HoursWeek.Keys, k => Assert.Equal([new TimeSpanV1("00:00", "24:00")], HoursWeek.FromOsm("24/7")!.Week[k]!));
        Assert.All(HoursWeek.Keys, k => Assert.Equal([new TimeSpanV1("10:00", "18:00")], HoursWeek.FromOsm("10:00-18:00")!.Week[k]!));
        var wrap = HoursWeek.FromOsm("Sa-Mo 11:00-15:00")!;
        Assert.NotNull(wrap.Week["sun"]);
        Assert.NotNull(wrap.Week["mon"]);
        Assert.Null(wrap.Week["tue"]);
        Assert.Equal(["праздничные дни — выходной"], HoursWeek.FromOsm("Mo-Fr 10:00-17:00; PH off")!.Exceptions);
    }

    [Theory]
    [InlineData("May-Sep Mo-Su 10:00-20:00")]
    [InlineData("Mo-Fr 10:00-18:00 || \"по записи\"")]
    [InlineData("sunrise-sunset")]
    [InlineData("Mo-Fr 10:00+")]
    [InlineData("Mo-Fr 25:00-26:00")]
    [InlineData("")]
    public void Osm_Unreliable_IsNull(string raw) => Assert.Null(HoursWeek.FromOsm(raw));

    [Fact]
    public void Russian_CommonForms()
    {
        var a = HoursWeek.FromRussian("Вт–Вс 10:00–18:00, пн — выходной")!;
        Assert.Empty(a.Week["mon"]!);
        Assert.Equal([new TimeSpanV1("10:00", "18:00")], a.Week["sat"]!);
        var b = HoursWeek.FromRussian("Ежедневно с 9:00 до 21:00")!;
        Assert.All(HoursWeek.Keys, k => Assert.Equal([new TimeSpanV1("09:00", "21:00")], b.Week[k]!));
        var c = HoursWeek.FromRussian("Часы работы: Пн-Пт: 10.00-19.00; Сб: 11:00-16:00; Вс: выходной")!;
        Assert.Equal([new TimeSpanV1("10:00", "19:00")], c.Week["fri"]!);
        Assert.Equal([new TimeSpanV1("11:00", "16:00")], c.Week["sat"]!);
        Assert.Empty(c.Week["sun"]!);
        var d = HoursWeek.FromRussian("с понедельника по пятницу 9:00–17:00")!;
        Assert.NotNull(d.Week["wed"]);
        Assert.Null(d.Week["sat"]);
    }

    [Theory]
    [InlineData("Летом 10:00–20:00, зимой 10:00–17:00")]
    [InlineData("Пн–Пт 10:00–18:00, перерыв 13:00–14:00")]
    [InlineData("Касса работает до 17:30")]
    [InlineData("Последняя среда месяца — санитарный день")]
    [InlineData("…ежедневно 10:00–18:00")]
    [InlineData("Открыто")]
    [InlineData("Пн–Пт 10:00")]
    public void Russian_Unreliable_IsNull(string text) => Assert.Null(HoursWeek.FromRussian(text));
}

public class ProfileV1Tests
{
    [Fact]
    public void Defaults_AndStoryTopics()
    {
        var p = Profile.From(null);
        Assert.Equal(("guide", "medium", "ru", 60), (p.Style, p.Depth, p.Language, p.TimeBudgetMinutes));
        Assert.Empty(p.Interests);
        var s = Profile.From(new ProfileV1 { Interests = ["architecture", "iconsFrescoes"], Style = "art" }).ToStory(["f1"]);
        // главные темы обоих интересов — первыми (блоки берут первые две)
        Assert.Equal(["architecture", "icons", "architecture_details"], s.Interests);
        Assert.Equal("art", s.Style);
        Assert.Equal(["f1"], s.SeenFactIds);
        Assert.Equal("kids", Profile.From(new ProfileV1 { WithChild = true }).ToStory(null).Style);
        Assert.Equal("more", Profile.From(new ProfileV1 { Interests = ["legends"] }).ToStory(null).Legends);
        var prefs = Profile.From(new ProfileV1 { Interests = ["viewsPhoto"], Transport = "car", TimeBudgetMinutes = 120 }).ToPreferences();
        Assert.Equal((Transport.Car, 120), (prefs.Transport, prefs.TimeBudgetMinutes));
        Assert.Equal([Interest.ViewsPhoto], prefs.Interests);
    }

    [Theory]
    [InlineData("style", "novel")]
    [InlineData("depth", "huge")]
    [InlineData("language", "de")]
    [InlineData("transport", "boat")]
    public void UnknownValue_Is400(string field, string value)
    {
        var p = new ProfileV1();
        typeof(ProfileV1).GetProperty(char.ToUpperInvariant(field[0]) + field[1..])!.SetValue(p, value);
        var ex = Assert.Throws<GuideValidationException>(() => Profile.From(p));
        Assert.Equal(400, ex.Status);
        Assert.Contains($"profile.{field}", ex.Errors!.Keys);
    }

    [Fact]
    public void TooManyInterests_AndBudget_Are400()
    {
        Assert.Throws<GuideValidationException>(() => Profile.From(new ProfileV1 { Interests = ["architecture", "legends", "viewsPhoto"] }));
        Assert.Throws<GuideValidationException>(() => Profile.From(new ProfileV1 { Interests = ["sports"] }));
        Assert.Throws<GuideValidationException>(() => Profile.From(new ProfileV1 { TimeBudgetMinutes = 5 }));
    }
}

public class StoryMappingTests
{
    static StoryResult Sample() => new()
    {
        ObjectId = "wd:Q1", ObjectName = "Тестовый храм",
        Steps =
        [
            new StoryStep { Id = "s1", Block = "history", Title = "История", Form = "timeline", Text = "Вступление [1].", ForWhom = "вы выбрали интерес «архитектура»",
                Look = ["фасад"], Gist = "служебное", Topics = ["x"], Status = "validated",
                Items = [new StoryBlockItem { Date = "1433 год", Text = "Заложен [1].", Mark = "document", PhotoHint = "служебное",
                    Photo = new StoryMedia { Url = "https://img/1.jpg", PageUrl = "https://page/1", Caption = "Вид", Source = "Wikimedia Commons", Match = "verified", License = "CC BY-SA 4.0" } }],
                Media = [new StoryMedia { Url = "https://img/2.jpg", Caption = "1910 Общий вид", Source = "PastVu", Match = "probable" }],
                Extras = [new StoryExtra { Type = "quote", Text = "Цитата", Who = "Летопись" }, new StoryExtra { Type = "timeline", Items = [new() { Date = "1", Text = "2" }] }] },
            new StoryStep { Id = "s2", Text = "Найди крест.", Question = "Сколько куполов?" },
        ],
        Fragments = [new StoryFragment(1, "https://src/1", "Статья", "длинный текст источника")],
        Timeline = [new StoryTimelineItem { Date = "1433", Text = "Заложен", Certainty = "tradition", SourceIds = [1] }],
        ExtraFacts = [new KnowledgeFact { Id = "f1", Text = "Факт", Certainty = "hypothesis", SourceIds = [1] }],
        Routes = [new StoryRoute { Title = "Куда дальше", Line = [[1, 2]], Meters = 900, WalkMinutes = 12, Blurb = "служебное", Points =
        [
            new StoryRoutePoint { Name = "Музей", Kind = "музей", Lat = 1, Lon = 2, Interest = 3, Reason = "по вашему интересу", See = "Почему вам", OnRoute = true, Order = 1,
                CatalogId = "osm:way/1", HoursRaw = "Tu-Su 10:00-18:00", Hours = "вт–вс 10:00–18:00", HoursSource = "OpenStreetMap", Meters = 300, Extract = "служебное" },
            new StoryRoutePoint { Name = "Сквер", Kind = "место", Lat = 1, Lon = 2, Interest = 1, Reason = "рядом", See = "Там тихо", CatalogId = "osm:node/2",
                Hours = "Ежедневно 9:00–21:00", HoursUrl = "https://site", HoursSource = "site" },
        ] }],
        Header = new StoryHeader { Title = "Тестовый храм", Type = "храм", Date = "XV век", Status = "", Lat = 58.5, Lon = 31.2 },
        Essence = "Суть.",
        Note = "По теме «иконы» не нашлось источников.",
        Warnings = ["Знания проверены кодом: оставлено 3", "Режим работы из сети: найден у 1 из 2 точек без данных OSM."],
        Issues = [new StoryIssue { Kind = "cliche" }],
    };

    [Fact]
    public void Story_HasExactlyStandardShape()
    {
        var v = V1Map.Story(Sample(), new StoryObject { Id = "wd:Q1", Name = "Тестовый храм", Type = StoryObjectType.Church }, "osm:way/9", "ru");
        var json = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(v, GuideJson.Options))!.AsObject();
        Assert.Equal(["object", "essence", "cover", "blocks", "timeline", "facts", "gallery", "map", "sources", "warnings", "sparse"], json.Select(kv => kv.Key));
        Assert.Equal("osm:way/9", json["object"]!["id"].S());
        Assert.Equal("XV век", json["object"]!["built"].S());
        Assert.Null(json["object"]!["status"]);

        var b = json["blocks"]![0]!;
        Assert.Equal(["id", "title", "forYou", "form", "text", "look", "items", "extras", "photos"], b.AsObject().Select(kv => kv.Key));
        Assert.Equal("history", b["id"].S());
        Assert.Equal("архитектура", b["forYou"].S());
        var item = b["items"]![0]!;
        Assert.Equal("fact", item["mark"].S());
        Assert.Null(item["value"]);
        Assert.True(item["photo"]!["verified"]!.GetValue<bool>());
        Assert.Equal(["quote"], b["extras"].Arr().Select(e => e["type"].S()));   // мини-хронологии в стандарте нет
        Assert.Equal(["type", "text", "who"], b["extras"]![0]!.AsObject().Select(kv => kv.Key));
        Assert.Equal(1910, b["photos"]![0]!["year"]!.GetValue<int>());
        Assert.False(b["photos"]![0]!["verified"]!.GetValue<bool>());

        var kid = json["blocks"]![1]!;
        Assert.Null(kid["forYou"]);
        Assert.Equal("riddle", kid["extras"]![0]!["type"].S());

        Assert.Equal("tradition", json["timeline"]![0]!["mark"].S());
        Assert.Equal("hypothesis", json["facts"]![0]!["mark"].S());

        var pts = json["map"]!["points"]!.Arr().ToList();
        Assert.Equal(["place", "level", "reason", "see", "onRoute", "order", "source"], pts[0].AsObject().Select(kv => kv.Key));
        Assert.Equal("museum", pts[0]["place"]!["kind"].S());
        Assert.Equal("openstreetmap", pts[0]["place"]!["hours"]!["source"].S());
        Assert.Null(pts[0]["place"]!["hours"]!["week"]!["mon"]);
        Assert.Equal("https://www.openstreetmap.org/way/1", pts[0]["place"]!["hours"]!["url"].S());
        Assert.Null(pts[1]["order"]);
        Assert.Equal("web", pts[1]["place"]!["hours"]!["source"].S());
        Assert.NotNull(pts[1]["place"]!["hours"]!["week"]);

        Assert.Equal(["n", "title", "url"], json["sources"]![0]!.AsObject().Select(kv => kv.Key));
        // служебные отметки конвейера — не пользователю; заметка о пустом интересе — пользователю
        Assert.Equal(["По теме «иконы» не нашлось источников.", "Режим работы из сети: найден у 1 из 2 точек без данных OSM."], json["warnings"].Strings());

        // убранные поля (§7) нигде не встречаются
        var text = json.ToJsonString();
        foreach (var gone in new[] { "\"meters\"", "\"line\"", "\"blurb\"", "\"gist\"", "\"topics\"", "\"issues\"", "\"extract\"", "\"catalogId\"", "\"match\"", "\"photoHint\"", "\"walkMinutes\"", "\"nearby\"", "\"routes\"", "\"timings\"", "\"raw\"", "\"status\":\"validated\"" })
            Assert.DoesNotContain(gone, text);
    }

    [Fact]
    public void Route_StopsWithPlaces()
    {
        var a = new ObjectRef { Id = "osm:way/1", Name = "А", Categories = [ObjectCategory.Temple], Location = new GeoPoint(1, 2), OpeningHours = "Mo-Fr 10:00-18:00" };
        var b = new ObjectRef { Id = "osm:way/2", Name = "Б", Categories = [ObjectCategory.Viewpoint], Location = new GeoPoint(1, 2) };
        var r = new Route
        {
            Points = [new RoutePoint { Order = 1, Object = a, Reason = "причина", InterestLevel = 3, DistanceFromPreviousMeters = 100, VisitMinutes = 9 }, new RoutePoint { Order = 2, Object = b, Reason = "рядом", VisitMinutes = 6 }],
            Stops = [new RouteStop { Order = 1, Name = "А и ещё 1", PointIds = ["osm:way/1", "osm:way/2"], VisitMinutes = 15 }],
            TotalDistanceMeters = 500, Geometry = new GeoJsonLineString(), Message = "",
        };
        var v = V1Map.Route(r, "ru");
        var json = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(v, GuideJson.Options))!.AsObject();
        Assert.Equal(["stops", "returnMinutes", "returnMeters", "walkMinutes", "visitMinutes", "totalMinutes", "totalMeters", "geometry", "message", "warnings"], json.Select(kv => kv.Key));
        Assert.Null(json["message"]);
        Assert.Null(json["geometry"]);   // пустая линия — null
        var stop = json["stops"]![0]!;
        Assert.Equal(15, stop["visitMinutes"]!.GetValue<int>());
        Assert.Equal(["temple", "viewpoint"], stop["points"].Arr().Select(p => p["place"]!["kind"].S()));
        Assert.Equal(["place", "level", "reason", "walkMinutes", "walkMeters", "visitMinutes"], stop["places"]![0]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("Mon–Fri 10:00–18:00", V1Map.Route(r, "en").Stops[0].Points[0].Place.Hours!.Text);
        Assert.DoesNotContain("istance", json.ToJsonString());
    }
}

public class StoryTranslatorTests
{
    sealed class FakeLlm(Func<string, string> answer) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var user = body["messages"]![1]!["content"]!.GetValue<string>();
            var reply = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["content"] = answer(user) } }) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task TranslatesCyrillic_KeepsCites_Memoizes()
    {
        // «перевод» стаба: EN + исходник без ссылок у второго элемента — код обязан вернуть ссылку
        var fake = new FakeLlm(user =>
        {
            Assert.Contains("Текст", user);   // кириллица уходит модели как есть, не escape-кодами
            var items = JsonNode.Parse(user[user.IndexOf('[')..])!.AsArray();
            return new JsonObject { ["items"] = new JsonArray(items.Select((x, i) => (JsonNode)new JsonObject
            {
                ["id"] = x!["id"]!.GetValue<string>(),
                ["text"] = i == 1 ? "EN text without cite" : "EN " + x["text"]!.GetValue<string>().Replace("Текст", "Text"),
            }).ToArray()) }.ToJsonString();
        });
        var llm = new StoryLlm(new HttpClient(fake), new StoryOptions { BaseUrl = "http://stub.invalid/v1", GeminiApiKey = "x", Retries = 0 });
        StoryLlm.MinIntervalSeconds = 0;
        var t = new StoryTranslator(llm, "m", "");
        var blocks = new List<BlockV1> { new() { Title = "История", Text = "Текст [1].", Look = ["фасад"], Items = [new BlockItemV1 { Text = "Событие [2]", Date = "1433" }] } };
        await t.BlocksAsync(blocks, CancellationToken.None);
        Assert.StartsWith("EN", blocks[0].Title);
        Assert.Equal("EN text without cite [1]", blocks[0].Text);
        Assert.Equal("1433", blocks[0].Items[0].Date);   // без кириллицы — не отправляется
        var calls = fake.Calls;
        var story = new StoryV1 { Blocks = [new() { Title = "История", Text = "Текст [1]." }] };
        await t.StoryAsync(story, CancellationToken.None);
        Assert.Equal(calls, fake.Calls);                  // уже переведённое — из памяти, без вызова
        Assert.Equal(blocks[0].Title, story.Blocks[0].Title);
    }
}

/// <summary>Эндпоинты v1 в mock-режиме: формат ошибок, health, схема профиля, поиск, распознавание, маршрут.</summary>
public class ApiV1EndpointTests
{
    [Fact]
    public async Task Health_AndProfileSchema()
    {
        await using var app = await GuideTestApp.StartAsync();
        var h = JsonNode.Parse(await app.Client.GetStringAsync("/health"))!;
        Assert.Equal("degraded", h["status"].S());   // mock: рассказ не строится
        Assert.Contains("storyLlm", h["checks"].Arr().Select(c => c["name"].S()));
        var s = JsonNode.Parse(await app.Client.GetStringAsync("/api/v1/profile/schema?lang=en"))!;
        Assert.Equal(["interests", "style", "depth", "withChild", "transport", "timeBudgetMinutes", "language"], s["fields"].Arr().Select(f => f["name"].S()));
        Assert.Equal("Architecture", s["fields"]![0]!["options"]![0]!["label"].S());
    }

    [Fact]
    public async Task Story_WithoutKey_Is503_InV1ErrorShape()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, b) = await app.PostAsync("/api/v1/story", new { objectId = "demo:sofia", profile = new { style = "guide" } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, s);
        Assert.Equal(["code", "message", "traceId"], b!.AsObject().Select(kv => kv.Key));
        Assert.Equal("provider_not_configured", b["code"].S());
    }

    [Fact]
    public async Task Story_BadProfile_Is400_AndMissingId_Is400()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, b) = await app.PostAsync("/api/v1/story", new { objectId = "x", profile = new { style = "novel" } });
        Assert.Equal(HttpStatusCode.BadRequest, s);
        Assert.Equal("bad_request", b!["code"].S());
        (s, b) = await app.PostAsync("/api/v1/story", "{not json");
        Assert.Equal(HttpStatusCode.BadRequest, s);
        Assert.Equal("bad_request", b!["code"].S());
        (s, b) = await app.PostAsync("/api/v1/story", new { profile = new { } });
        Assert.Equal("bad_request", b!["code"].S());
    }

    [Fact]
    public async Task Story_UnknownObject_Is404()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Story:ApiKey"] = "test-not-a-key" });
        var (s, b) = await app.PostAsync("/api/v1/story", new { objectId = "something:else" });
        Assert.Equal(HttpStatusCode.NotFound, s);
        Assert.Equal("object_not_found", b!["code"].S());
    }

    [Fact]
    public async Task Objects_SearchAndNearby_ReturnPlaces()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = JsonNode.Parse(await app.Client.GetStringAsync("/api/v1/objects?query=" + Uri.EscapeDataString("собор")))!;
        var first = r["objects"]!.Arr().First();
        Assert.Equal(["id", "name", "kind", "lat", "lon", "address", "photo", "website", "hours"], first.AsObject().Select(kv => kv.Key));
        var near = JsonNode.Parse(await app.Client.GetStringAsync($"/api/v1/objects?lat={Demo.Sofia.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}&lon={Demo.Sofia.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}"))!;
        Assert.NotEmpty(near["objects"]!.AsArray());
        using var bad = await app.Client.GetAsync("/api/v1/objects");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("bad_request", (await Http.ReadAsync(bad))!["code"].S());
        using var badLat = await app.Client.GetAsync("/api/v1/objects?lat=58,5&lon=31");
        Assert.Equal(HttpStatusCode.BadRequest, badLat.StatusCode);
    }

    [Fact]
    public async Task Recognize_V1_PhotoLatLon_ReturnsPlaces()
    {
        await using var app = await GuideTestApp.StartAsync();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Demo.Photo(Demo.SofiaColor));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "photo", "p.jpg");
        form.Add(new StringContent(Demo.Sofia.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture)), "lat");
        form.Add(new StringContent(Demo.Sofia.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture)), "lon");
        using var resp = await app.Client.PostAsync("/api/v1/objects/recognize", form);
        var r = (await Http.ReadAsync(resp))!;
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(["status", "candidates"], r.AsObject().Select(kv => kv.Key));
        Assert.Equal("recognized", r["status"].S());
        Assert.Equal("demo:sofia", r["candidates"]![0]!["id"].S());
        Assert.Null(r["candidates"]![0]!["candidateScore"]);

        using var empty = new MultipartFormDataContent { { new StringContent("58.5"), "lat" } };
        using var resp2 = await app.Client.PostAsync("/api/v1/objects/recognize", empty);
        Assert.Equal(HttpStatusCode.BadRequest, resp2.StatusCode);
        Assert.Equal(["code", "message", "traceId"], (await Http.ReadAsync(resp2))!.AsObject().Select(kv => kv.Key));
    }

    [Fact]
    public async Task Routes_V1_StopsAndMetrics()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, b) = await app.PostAsync("/api/v1/routes", new { origin = new { lat = Demo.Center.Latitude, lon = Demo.Center.Longitude }, profile = new { interests = new[] { "architecture" }, timeBudgetMinutes = 120 } });
        Assert.True(s == HttpStatusCode.OK, b?.ToJsonString());
        Assert.Equal(["stops", "returnMinutes", "returnMeters", "walkMinutes", "visitMinutes", "totalMinutes", "totalMeters", "geometry", "message", "warnings"], b!.AsObject().Select(kv => kv.Key));
        Assert.NotEmpty(b["stops"]!.AsArray());
        Assert.DoesNotContain("coordinates", b.ToJsonString());   // линия — [lat, lon], не GeoJSON
        var (s2, b2) = await app.PostAsync("/api/v1/routes", new { profile = new { } });
        Assert.Equal(HttpStatusCode.BadRequest, s2);
        Assert.Equal("bad_request", b2!["code"].S());
    }
}
