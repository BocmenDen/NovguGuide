using System.Net;
using System.Text.Json.Nodes;
using NovguGuide.Guide.Services;

namespace NovguGuide.Guide.Tests;

/// <summary>§8.1: сборка и запуск без ключей в mock-режиме, OpenAPI, схема настроек, health, ошибки ввода.</summary>
public class ApiTests
{
    [Fact]
    public async Task OpenApi_DescribesAllEndpoints()
    {
        await using var app = await GuideTestApp.StartAsync();
        var resp = await app.Client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var doc = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        var paths = doc["paths"]!.AsObject().Select(p => p.Key).ToHashSet();
        string[] expected =
        [
            "/api/v1/preferences/schema", "/api/v1/objects/recognize", "/api/v1/objects/search", "/api/v1/objects/nearby",
            "/api/v1/objects/research", "/api/v1/objects/card", "/api/v1/objects/timeline", "/api/v1/objects/timeline/image",
            "/api/v1/routes/generate", "/api/v1/quizzes/generate", "/health/live", "/health/ready",
        ];
        foreach (var p in expected) Assert.Contains(p, paths);
        Assert.Contains("multipart/form-data", doc["paths"]!["/api/v1/objects/recognize"]!["post"]!["requestBody"]!["content"]!.AsObject().Select(c => c.Key));
    }

    [Fact]
    public async Task PreferencesSchema_HasTypesDefaultsAndRussianLabels()
    {
        await using var app = await GuideTestApp.StartAsync();
        var schema = JsonNode.Parse(await app.Client.GetStringAsync("/api/v1/preferences/schema"))!;
        var fields = schema["fields"]!.Arr().ToList();
        Assert.True(fields.Count >= 18);
        var names = fields.Select(f => f["name"].S()).ToList();
        foreach (var n in new[] { "language", "objectCategories", "topicWeights", "narrativeStyle", "textLength", "legendDensity", "includeTimeline",
                                  "timelineImageMode", "timelineMaxEvents", "popularity", "routePointCount", "walkingRadiusMeters", "maxWalkingMinutes", "quizDifficulty" })
            Assert.Contains(n, names);
        Assert.All(fields, f => Assert.False(string.IsNullOrWhiteSpace(f["labelRu"]?.GetValue<string>())));
        var textLength = fields.Single(f => f["name"].S() == "textLength");
        Assert.Equal("medium", textLength["default"].S());
        Assert.Equal(["short", "medium", "detailed"], textLength["values"].Strings());
    }

    [Fact]
    public async Task Health_LiveAndReady_InMock()
    {
        await using var app = await GuideTestApp.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/health/live")).StatusCode);
        var ready = await app.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Contains("\"mock\"", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RealModeWithoutKeys_IsNotReady_AndNeverFallsBackToMock()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Mode"] = "Real" });
        var ready = await app.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);

        // Распознавание без провайдеров и тест без LLM — 503 provider_not_configured (сетевых вызовов нет).
        var (s1, b1) = await app.RecognizeAsync(Demo.Photo(Demo.SofiaColor), new { location = Demo.Sofia });
        Http.AssertProblem(s1, b1, 503, "provider_not_configured");
        var (s2, b2) = await app.PostAsync("/api/v1/quizzes/generate", new { materials = new[] { new { id = "m1", facts = new[] { new { id = "f1", text = "Факт для проверки." } } } } });
        Http.AssertProblem(s2, b2, 503, "provider_not_configured");
        Assert.DoesNotContain("DEMO", b2!.ToJsonString());
    }

    [Fact]
    public async Task InvalidInput_ReturnsProblemDetails()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s1, b1) = await app.PostAsync("/api/v1/objects/search", "{not json");
        Http.AssertProblem(s1, b1, 400, "validation_failed");

        var (s2, b2) = await app.PostAsync("/api/v1/objects/card", new JsonObject { ["object"] = new JsonObject { ["id"] = "demo:sofia" }, ["preferences"] = new JsonObject { ["textLength"] = "huge" } });
        Http.AssertProblem(s2, b2, 400, "validation_failed");

        var (s3, b3) = await app.PostAsync("/api/v1/objects/card", new { @object = Demo.SofiaRef, preferences = new { timelineMaxEvents = 99, routePointCount = 0 } });
        Http.AssertProblem(s3, b3, 400, "validation_failed");
        Assert.NotNull(b3!["errors"]!["preferences.timelineMaxEvents"]);

        var (s4, b4) = await app.PostAsync("/api/v1/objects/card", new { @object = new { id = "demo:atlantis", name = "Атлантида" } });
        Http.AssertProblem(s4, b4, 422, "unknown_object");

        var (s5, b5) = await app.PostAsync("/api/v1/objects/nearby", new { location = new { latitude = 123.0, longitude = 31.0 } });
        Http.AssertProblem(s5, b5, 400, "validation_failed");

        var tooMany = Enumerable.Range(0, 1001).Select(i => new { objectId = $"demo:x{i}", viewedAt = "2026-11-24T12:00:00Z" });
        var (s6, b6) = await app.PostAsync("/api/v1/objects/card", new { @object = Demo.SofiaRef, history = new { viewedObjects = tooMany } });
        Http.AssertProblem(s6, b6, 422, "history_limit_exceeded");
    }

    [Fact]
    public async Task RateLimit_Returns429Problem()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Limits:RequestsPerMinute"] = "2" });
        for (int i = 0; i < 2; i++) await app.OkAsync("/api/v1/objects/search", new { query = "Софийский" });
        var (s, b) = await app.PostAsync("/api/v1/objects/search", new { query = "Софийский" });
        Http.AssertProblem(s, b, 429, "rate_limited");
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task ExampleContext_IsAcceptedAsIs()
    {
        await using var app = await GuideTestApp.StartAsync();
        var ctx = Demo.ExampleContext();
        var body = new JsonObject { ["object"] = JsonNode.Parse("""{"id":"demo:palace","name":"Владычная палата"}"""), ["preferences"] = ctx["preferences"]!.DeepClone(), ["history"] = ctx["history"]!.DeepClone() };
        var card = await app.OkAsync("/api/v1/objects/card", body);
        Assert.Equal("demo:palace", card["object"]!["id"].S());
    }
}

/// <summary>§8.2: распознавание.</summary>
public class RecognitionTests
{
    [Fact]
    public async Task PhotoAndGps_RecognizesObject_WithEvidence()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, r) = await app.RecognizeAsync(Demo.Photo(Demo.SofiaColor), new { location = Demo.Sofia, accuracyMeters = 15, locale = "ru" });
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.Equal("recognized", r!["status"].S());
        var c = r["candidates"]!.Arr().Single();
        Assert.Equal("demo:sofia", c["id"].S());
        Assert.True(c["candidateScore"]!.GetValue<double>() > 0);
        Assert.NotEmpty(c["evidence"]!.AsArray());
        Assert.Contains(r["warnings"].Strings(), w => w.StartsWith("DEMO"));
    }

    [Fact]
    public async Task NearestObjectIsNotChosenAutomatically()
    {
        await using var app = await GuideTestApp.StartAsync();
        // Снято у Софийского собора, но на фото — Владычная палата.
        var (_, r) = await app.RecognizeAsync(Demo.Photo(Demo.PalaceColor), new { location = Demo.Sofia });
        Assert.Equal("recognized", r!["status"].S());
        Assert.Equal("demo:palace", r["candidates"]!.Arr().Single()["id"].S());
    }

    [Fact]
    public async Task Ambiguous_ReturnsSeveralCandidates()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, r) = await app.RecognizeAsync(Demo.Photo(Demo.AmbiguousColor), new { location = Demo.Sofia });
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.Equal("ambiguous", r!["status"].S());
        var ids = r["candidates"]!.Arr().Select(c => c["id"].S()).ToList();
        Assert.Contains("demo:sofia", ids);
        Assert.Contains("demo:belfry", ids);
    }

    [Fact]
    public async Task UnknownObject_IsNotFound200()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, r) = await app.RecognizeAsync(Demo.Photo(Demo.UnknownColor), new { location = Demo.Sofia });
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.Equal("notFound", r!["status"].S());
        Assert.Empty(r["candidates"]!.AsArray());
    }

    [Fact]
    public async Task NoGps_StillWorks_WithReliabilityWarning()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, r) = await app.RecognizeAsync(Demo.Photo(Demo.MillenniumColor), null);
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.Equal("demo:millennium", r!["candidates"]!.Arr().First()["id"].S());
        Assert.Contains(r["warnings"].Strings(), w => w.Contains("GPS не передан"));
        Assert.Null(r["candidates"]!.Arr().First()["distanceMeters"]);
    }

    [Fact]
    public async Task LowGpsAccuracy_IsReported()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (_, r) = await app.RecognizeAsync(Demo.Photo(Demo.SofiaColor), new { location = Demo.Sofia, accuracyMeters = 400 });
        Assert.Contains(r!["warnings"].Strings(), w => w.Contains("Точность GPS низкая"));
    }

    [Fact]
    public async Task CorruptedPhoto_422()
    {
        await using var app = await GuideTestApp.StartAsync();
        byte[] broken = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        var (s, b) = await app.RecognizeAsync(broken, new { location = Demo.Sofia });
        Http.AssertProblem(s, b, 422, "photo_corrupted");
    }

    [Fact]
    public async Task PhotoOverLimit_413()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Limits:MaxPhotoBytes"] = "20000" });
        var big = new byte[30000];
        Demo.Photo(Demo.SofiaColor).AsSpan(0, 3).CopyTo(big);
        var (s, b) = await app.RecognizeAsync(big, new { location = Demo.Sofia });
        Http.AssertProblem(s, b, 413, "photo_too_large");
    }

    [Fact]
    public async Task MegapixelLimit_413()
    {
        await using var app = await GuideTestApp.StartAsync(new Dictionary<string, string?> { ["Guide:Limits:MaxPhotoMegapixels"] = "1" });
        var (s, b) = await app.RecognizeAsync(Demo.Photo(Demo.SofiaColor, 1500, 1000), new { location = Demo.Sofia });
        Http.AssertProblem(s, b, 413, "photo_too_large");
    }

    [Fact]
    public async Task UnsupportedFormat_415_And_MissingPhoto_400()
    {
        await using var app = await GuideTestApp.StartAsync();
        byte[] gif = [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0];
        var (s, b) = await app.RecognizeAsync(gif, new { location = Demo.Sofia }, "p.gif", "image/gif");
        Http.AssertProblem(s, b, 415, "unsupported_media_type");

        using var form = new MultipartFormDataContent { { new StringContent("{}"), "context" } };
        using var resp = await app.Client.PostAsync("/api/v1/objects/recognize", form);
        Http.AssertProblem(resp.StatusCode, await Http.ReadAsync(resp), 400, "photo_missing");
    }

    [Fact]
    public async Task PngIsAccepted()
    {
        await using var app = await GuideTestApp.StartAsync();
        var (s, r) = await app.RecognizeAsync(Demo.Photo(Demo.SofiaColor, format: SkiaSharp.SKEncodedImageFormat.Png), new { location = Demo.Sofia }, "p.png", "image/png");
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.Equal("demo:sofia", r!["candidates"]!.Arr().First()["id"].S());
    }

    [Fact]
    public void Sanitize_RemovesExif_AndLimitsSize()
    {
        var processor = new PhotoProcessor(new GuideOptions { Limits = { PhotoMaxSide = 800 } });
        var input = Demo.PhotoWithExif(Demo.SofiaColor);
        Assert.Contains("Exif", System.Text.Encoding.ASCII.GetString(input));
        var output = processor.Sanitize(input);
        Assert.DoesNotContain("Exif", System.Text.Encoding.ASCII.GetString(output));
        Assert.Equal("image/jpeg", PhotoProcessor.Detect(output));

        using var big = SkiaSharp.SKBitmap.Decode(processor.Sanitize(Demo.Photo(Demo.SofiaColor, 2000, 1000)));
        Assert.Equal(800, big.Width);
        Assert.Equal(400, big.Height);
    }
}

/// <summary>§8.3: поиск и объекты рядом.</summary>
public class SearchTests
{
    [Theory]
    [InlineData("Софийский собор", "demo:sofia")]
    [InlineData("софийск", "demo:sofia")]
    [InlineData("Ярослав", "demo:yaroslav")]
    [InlineData("Тысячелетие", "demo:millennium")]
    public async Task SearchByNameAndPartialName(string query, string expected)
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/objects/search", new { query, limit = 5 });
        Assert.Equal(expected, r["items"]!.Arr().First()["id"].S());
    }

    [Fact]
    public async Task Search_EmptyResult_HasWarning()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/objects/search", new { query = "Эйфелева башня" });
        Assert.Empty(r["items"]!.AsArray());
        Assert.NotEmpty(r["warnings"]!.AsArray());
    }

    [Fact]
    public async Task Nearby_RespectsRadius_AndSortsByDistance()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/objects/nearby", new { location = Demo.Sofia, radiusMeters = 300, limit = 20 });
        var items = r["items"]!.Arr().ToList();
        var ids = items.Select(i => i["object"]!["id"].S()).ToList();
        Assert.Contains("demo:palace", ids);
        Assert.Contains("demo:millennium", ids);
        Assert.DoesNotContain("demo:yaroslav", ids);
        Assert.DoesNotContain("demo:yuriev", ids);
        Assert.All(items, i => Assert.True(i["distanceMeters"]!.GetValue<double>() <= 300));
        var d = items.Select(i => i["distanceMeters"]!.GetValue<double>()).ToList();
        Assert.Equal(d.OrderBy(x => x), d);

        var wide = await app.OkAsync("/api/v1/objects/nearby", new { location = Demo.Sofia, radiusMeters = 5000, limit = 20 });
        Assert.Contains("demo:yuriev", wide["items"]!.Arr().Select(i => i["object"]!["id"].S()));
    }

    [Fact]
    public async Task Nearby_MarksViewed_AndValidatesRadius()
    {
        await using var app = await GuideTestApp.StartAsync();
        var r = await app.OkAsync("/api/v1/objects/nearby", new
        {
            location = Demo.Sofia, radiusMeters = 500, limit = 20,
            preferences = new { avoidViewed = false },
            history = new { viewedObjects = new[] { new { objectId = "demo:sofia", viewedAt = "2026-11-24T12:00:00Z" } } },
        });
        Assert.True(r["items"]!.Arr().Single(i => i["object"]!["id"].S() == "demo:sofia")["viewed"]!.GetValue<bool>());
        var (s, b) = await app.PostAsync("/api/v1/objects/nearby", new { location = Demo.Sofia, radiusMeters = 1_000_000 });
        Http.AssertProblem(s, b, 400, "validation_failed");
    }
}
